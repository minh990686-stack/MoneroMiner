using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace MoneroMining.Mining;

/// <summary>
/// Managed wrapper around the native <c>randomx.dll</c> library (Monero's RandomX PoW algorithm).
/// Provides P/Invoke bindings for dataset creation, VM lifecycle, and hash calculation.
/// Falls back to a managed (but invalid) hash if the native DLL is not present, logging a warning.
/// </summary>
public sealed class RandomXEngine : IDisposable
{
    // ── Native bindings ───────────────────────────────────────────────────
    private const string LibraryName = "randomx";

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr randomx_alloc_cache(uint flags);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void randomx_init_cache(IntPtr cache, byte[] key, uint keySize);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr randomx_alloc_dataset(uint flags);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong randomx_dataset_item_count();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void randomx_init_dataset(IntPtr dataset, IntPtr cache, ulong startItem, ulong itemCount);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr randomx_create_vm(uint flags, IntPtr cache, IntPtr dataset);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void randomx_calculate_hash(IntPtr vm, byte[] input, uint inputSize, byte[] output);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void randomx_destroy_vm(IntPtr vm);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void randomx_release_dataset(IntPtr dataset);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void randomx_release_cache(IntPtr cache);

    // ── Constants ─────────────────────────────────────────────────────────
    private const uint RANDOMX_FLAG_DEFAULT     = 0;
    private const uint RANDOMX_FLAG_LARGE_PAGES = 1;
    private const uint RANDOMX_FLAG_HARD_AES    = 2;
    private const uint RANDOMX_FLAG_FULL_MEM    = 4;
    private const uint RANDOMX_FLAG_JIT         = 8;
    private const uint RANDOMX_FLAG_SECURE      = 16;

    // ── State ─────────────────────────────────────────────────────────────
    private readonly ILogger _logger;

    /// <summary>Whether the native randomx.dll was loaded successfully.</summary>
    public bool IsNativeAvailable { get; }

    private IntPtr _cache;
    private IntPtr _dataset;
    private bool _disposed;

    /// <summary>Current seed hash this engine was initialised with (hex).</summary>
    public string? CurrentSeedHash { get; private set; }

    /// <summary>Approximate time the dataset took to initialise.</summary>
    public TimeSpan DatasetInitTime { get; private set; }

    // ── Per-thread VM pool ────────────────────────────────────────────────
    // Creating/destroying a VM per hash is too expensive; pool one VM per thread.
    // ThreadLocal DOES NOT track all values — we must maintain our own list
    // of all VMs so ReleaseNativeResources() can destroy every VM before
    // releasing the cache/dataset.  Failing to do this causes use-after-free
    // in the native randomx.dll → instant AccessViolationException → process kill.
    //
    // CRITICAL: ReaderWriterLockSlim protects against the TOCTOU race where
    // a worker thread is mid-hash while ReleaseNativeResources() destroys its VM.
    // Workers take a READ lock during CalculateHash(); re-init takes a WRITE lock.
    // Without this, use-after-free in native code kills the entire process instantly.
    private static readonly ThreadLocal<IntPtr> _threadVm = new(() => IntPtr.Zero, trackAllValues: false);
    private static readonly object _vmCreateLock = new();
    private readonly List<IntPtr> _allVms = new();           // all created VMs (any thread)
    private readonly object _allVmsLock = new();
    private volatile bool _isReinitializing;                  // guards concurrent re-init
    private readonly object _reinitLock = new();
    private readonly ReaderWriterLockSlim _vmLock = new(LockRecursionPolicy.SupportsRecursion);

    // ── Ctor ──────────────────────────────────────────────────────────────
    public RandomXEngine(ILogger logger)
    {
        _logger = logger;

        try
        {
            // Touch a native function to confirm the DLL loads
            var test = randomx_dataset_item_count();
            _ = test; // suppress unused
            IsNativeAvailable = true;
            _logger.LogInfo("RandomX native library (randomx.dll) loaded successfully.");
        }
        catch (DllNotFoundException)
        {
            IsNativeAvailable = false;
            _logger.LogWarning(
                "randomx.dll NOT FOUND. Real RandomX hashing is unavailable. " +
                "All blocks will be REJECTED by the daemon. " +
                "Please compile randomx.dll (https://github.com/tevador/RandomX) " +
                "and place it in the application directory.");
        }
        catch (Exception ex)
        {
            IsNativeAvailable = false;
            _logger.LogWarning($"Failed to load randomx.dll: {ex.Message}. All blocks will be rejected.");
        }
    }

    // ── Public API ────────────────────────────────────────────────────────

    /// <summary>
    /// Initialises (or re-initialises) the RandomX cache and dataset asynchronously from a seed hash.
    /// This must be called whenever the daemon provides a new block template with a
    /// different seed hash. Dataset initialisation can take 2–5 seconds and ~2 GiB RAM.
    /// </summary>
    public async Task InitialiseAsync(string? seedHash)
    {
        if (!IsNativeAvailable)
            return;

        string key = (!string.IsNullOrWhiteSpace(seedHash) && seedHash.Length >= 64)
            ? seedHash
            : new string('0', 64);

        if (key == CurrentSeedHash && _cache != IntPtr.Zero)
            return; // Already initialised for this seed

        // Prevent concurrent re-inits from racing each other.
        // If a re-init is already in progress, skip (the in-progress one
        // will be for the same or newer seed).
        lock (_reinitLock)
        {
            if (_isReinitializing)
            {
                _logger.LogDebug("RandomX re-initialisation already in progress; skipping duplicate request.");
                return;
            }
            _isReinitializing = true;
        }

        try
        {
            _logger.LogInfo($"Initialising RandomX dataset for seed {key[..16]}... (background task)");

            await Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                ReleaseNativeResources();

                byte[] keyBytes = Convert.FromHexString(key);
                _cache = randomx_alloc_cache(RANDOMX_FLAG_DEFAULT);
                if (_cache == IntPtr.Zero)
                    throw new OutOfMemoryException("randomx_alloc_cache returned NULL.");

                randomx_init_cache(_cache, keyBytes, (uint)keyBytes.Length);

                _dataset = randomx_alloc_dataset(RANDOMX_FLAG_DEFAULT);
                if (_dataset == IntPtr.Zero)
                {
                    randomx_release_cache(_cache);
                    _cache = IntPtr.Zero;
                    throw new OutOfMemoryException("randomx_alloc_dataset returned NULL.");
                }

                ulong itemCount = randomx_dataset_item_count();
                randomx_init_dataset(_dataset, _cache, 0, itemCount);

                sw.Stop();
                DatasetInitTime = sw.Elapsed;
                CurrentSeedHash = key;
                _logger.LogInfo($"RandomX dataset ready in {DatasetInitTime.TotalSeconds:F1}s.");
            });
        }
        finally
        {
            lock (_reinitLock)
            {
                _isReinitializing = false;
            }
        }
    }

    /// <summary>
    /// Computes the 32-byte RandomX hash of <paramref name="input"/>.
    /// This is the real Monero PoW hash function.
    /// </summary>
    /// <returns>32-byte hash result.</returns>
    public byte[] CalculateHash(byte[] input)
    {
        if (!IsNativeAvailable || _dataset == IntPtr.Zero)
        {
            // No native library — return a deterministic but INVALID hash.
            // The log warning at startup already told the user that blocks will be rejected.
            return ComputeFallbackHash(input);
        }

        // Take a READ lock to prevent ReleaseNativeResources() from destroying
        // the underlying cache/dataset/VM while we are inside the native call.
        // Without this, a concurrent re-init can cause use-after-free in the
        // native randomx.dll → AccessViolationException → instant process kill.
        _vmLock.EnterReadLock();
        try
        {
            // Double-check after acquiring the read lock — the dataset may have
            // been released between the initial check and lock acquisition.
            if (_isReinitializing || _dataset == IntPtr.Zero || _cache == IntPtr.Zero)
            {
                return ComputeFallbackHash(input);
            }

            IntPtr vm = GetOrCreateThreadVm();

            byte[] output = new byte[32];

            // Wrap native call — AccessViolationException from randomx.dll is a
            // Corrupted State Exception that can kill the process if unhandled.
            try
            {
                randomx_calculate_hash(vm, input, (uint)input.Length, output);
            }
            catch (Exception ex)
            {
                _logger.LogError($"RandomX native hash failed: {ex.GetType().Name} — {ex.Message}. Falling back to invalid hash.");
                return ComputeFallbackHash(input);
            }

            return output;
        }
        finally
        {
            _vmLock.ExitReadLock();
        }
    }

    /// <summary>
    /// Verifies a hash meets the Monero network difficulty target using
    /// the exact formula: <c>hash_as_number * difficulty <= 2^256 - 1</c>.
    /// </summary>
    /// <param name="hash">32-byte hash (from RandomX).</param>
    /// <param name="difficulty">Network difficulty (e.g. ~400e9 for mainnet).</param>
    public static bool MeetsDifficulty(byte[] hash, ulong difficulty)
    {
        if (difficulty == 0)
            return false;

        // Monero interprets the 32-byte hash as a little-endian unsigned integer.
        // The check is:  hash_value * difficulty <= 2^256 - 1
        // This is equivalent to: hash_value <= floor(2^256 / difficulty)
        // which is how most miners implement it.
        //
        // Using BigInteger for correctness. On .NET 10 this is well-optimised.
        var hashVal = new BigInteger(hash, isUnsigned: true, isBigEndian: false); // little-endian
        var maxTarget = BigInteger.Pow(2, 256) - 1;

        try
        {
            var scaled = hashVal * difficulty;
            return scaled <= maxTarget;
        }
        catch
        {
            return false;
        }
    }

    // ── Thread-local VM management ────────────────────────────────────────
    private IntPtr GetOrCreateThreadVm()
    {
        var vm = _threadVm.Value;
        if (vm != IntPtr.Zero)
            return vm;

        lock (_vmCreateLock)
        {
            if (_cache == IntPtr.Zero)
                throw new InvalidOperationException("RandomX cache not initialised. Call Initialise() first.");

            vm = randomx_create_vm(RANDOMX_FLAG_DEFAULT, _cache, _dataset);
            if (vm == IntPtr.Zero)
                throw new OutOfMemoryException("randomx_create_vm returned NULL.");

            _threadVm.Value = vm;

            // Track this VM so we can destroy it from any thread during re-init / dispose
            lock (_allVmsLock)
            {
                _allVms.Add(vm);
            }
        }
        return vm;
    }

    // ── Fallback (invalid) hash when native library is missing ───────────
    private static byte[] ComputeFallbackHash(byte[] input)
    {
        // This is NOT RandomX and will never produce a valid block.
        // The user was already warned. We just need something deterministic
        // so the mining loop doesn't crash outright.
        using var sha = System.Security.Cryptography.SHA256.Create();
        return sha.ComputeHash(input);
    }

    // ── Cleanup ───────────────────────────────────────────────────────────
    private void ReleaseNativeResources()
    {
        // Acquire WRITE lock: blocks all CalculateHash() calls (readers) until
        // we finish destroying VMs, dataset, and cache.  Without this, a worker
        // thread in CalculateHash() holds a read lock but ReleaseNativeResources
        // can still run and destroy the VM mid-hash → use-after-free → process kill.
        _vmLock.EnterWriteLock();
        try
        {
            // 1. Destroy ALL per-thread VMs (not just the calling thread's).
            //    ThreadLocal only tracks the current thread's value — the list
            //    _allVms holds every VM so we don't orphan any.
            List<IntPtr> vmsToDestroy;
            lock (_allVmsLock)
            {
                vmsToDestroy = new List<IntPtr>(_allVms);
                _allVms.Clear();
            }

            foreach (var vm in vmsToDestroy)
            {
                if (vm != IntPtr.Zero)
                {
                    try { randomx_destroy_vm(vm); }
                    catch { /* best-effort */ }
                }
            }

            // Also clear the calling thread's TLS slot
            try { _threadVm.Value = IntPtr.Zero; } catch { }

            // 2. Release dataset BEFORE cache (dataset may reference cache memory)
            if (_dataset != IntPtr.Zero)
            {
                randomx_release_dataset(_dataset);
                _dataset = IntPtr.Zero;
            }

            // 3. Release cache
            if (_cache != IntPtr.Zero)
            {
                randomx_release_cache(_cache);
                _cache = IntPtr.Zero;
            }

            CurrentSeedHash = null;
        }
        finally
        {
            _vmLock.ExitWriteLock();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseNativeResources();
    }
}