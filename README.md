# MoneroMiner (Windows GUI)

> **100% built by deepseek v4 pro**

A professional, user-friendly Windows 10/11 application for mining Monero (XMR) with CPU and NVIDIA GPU support.

## 🧱 Built On

MoneroMiner is a **.NET 10.0 WPF desktop application** written in **C#**, leveraging the following core technologies:

| Layer | Technology | Purpose |
|---|---|---|
| **Runtime** | .NET 10.0 (Windows Desktop) | Application host, WPF UI framework, and managed runtime |
| **CPU Mining** | RandomX (via `randomx.dll`) | Native C library for RandomX proof-of-work hashing, P/Invoked from C# |
| **GPU Mining** | NVIDIA CUDA (`nvcuda.dll`) | PTX kernel execution for parallel GPU hash computation |
| **GPU Telemetry** | NVML (`nvml.dll`) | Real-time power draw, temperature, and utilization readings |
| **Pool Protocol** | Stratum (JSON-RPC over TCP) | Standard mining pool communication for job fetching and share submission |
| **Daemon RPC** | Monero Daemon JSON-RPC (`monerod`) | Solo mining mode via local or remote Monero daemon |
| **Wallet RPC** | Monero Wallet JSON-RPC (`monero-wallet-rpc`) | Wallet integration for block template creation in solo mining |
| **System Monitoring** | WMI (`System.Management`) | CPU/Memory telemetry and hardware detection queries |
| **GPU Detection** | WMI + CUDA Device API | Multi-pass GPU discovery for model, compute capability, and VRAM |
| **Configuration** | `System.Text.Json` | JSON-based configuration with schema validation |
| **Logging** | Custom file logger + `System.Diagnostics` | Daily rolling logs and structured crash diagnostics |

![Mining Dashboard](https://via.placeholder.com/800x450.png?text=MoneroMiner+GUI+Dashboard)

## 🚀 Key Features

- **Modern WPF Dashboard**: Monitor total hash rate, CPU/GPU usage, power draw, and uptime in real-time.
- **GPU Auto-Detection**: Automatically detects installed NVIDIA GPUs and applies optimized mining presets (threads per multiprocessor, intensity, power limits).
- **NVML Power Monitoring**: Real-time GPU power consumption, temperature, and utilization via NVIDIA Management Library.
- **System Power Dashboard**: Combined CPU + GPU power display with color-coded thresholds and breakdown tooltips.
- **Intelligent Throttling**: Built-in CPU usage limiter and temperature protection to keep your PC responsive while mining.
- **Crash Logger**: Centralized crash reporting with full environment diagnostics saved to `%LOCALAPPDATA%\MoneroMiner\crash.log`.
- **Dynamic Logs**: Integrated console to track pool connections, share submissions, and auto-detection results.

## 🛠️ Installation & Setup

1. **Prerequisites**: Ensure you have the [.NET 10.0 Desktop Runtime](https://dotnet.microsoft.com/download) installed.
2. **Download**: Extract the latest release to a folder on your Windows PC.
3. **Launch**: Open `MoneroMiner.exe`.

## 📖 Usage Guide

### 1. Configuration

- **Monero (XMR)**: Enter your wallet address (starting with `4`) and choose a pool (default is MoneroOcean).
- **GPU Settings**: Click **Auto-Detect GPU** to automatically detect your NVIDIA hardware and apply optimized settings. Manual overrides are available for device index and intensity.
- **Resources**: Use the "Resource Limits" section to cap CPU/GPU usage and configure temperature protection thresholds.

### 2. Monitoring

- **System Power Card**: Combined CPU + GPU power consumption with real-time color coding (green for efficient, yellow for moderate, red for high draw).
- **GPU Stats**: Temperature, utilization, and power draw updated live via NVML.
- **Logs**: Detailed technical feedback including auto-detection results in the bottom console area.

## 🎮 GPU Auto-Detection

The miner automatically detects your NVIDIA GPU via WMI and CUDA device queries, then applies optimized settings:

| GPU Tier | Compute Capability | Examples | Threads/SM |
|---|---|---|---|
| **Ultra** | 8.9+ | RTX 4090, 4080 | 192 |
| **High** | 8.0–8.6 | RTX 3090, 3070 | 128 |
| **Medium** | 6.1–7.5 | RTX 2060, GTX 1660 | 64 |
| **Low** | 5.0–6.0 | GTX 1080, 1050 | 32 |
| **Not Capable** | < 5.0 | GT 710, iGPU | — |

GPU mining requires CUDA Compute Capability 5.0+ (Maxwell architecture or newer).

## ⚡ NVML Power Monitoring

Real-time GPU telemetry via NVIDIA's native management library (`nvml.dll`):

- **GPU Power**: Live wattage read from the GPU VRM (milliwatt precision, converted to watts).
- **GPU Temperature**: Die temperature in Celsius.
- **GPU Utilization**: Core utilization percentage (0–100%).
- **Combined System Power**: CPU power estimate + GPU NVML reading — displayed on the dashboard with color-coded thresholds:
  - 🟢 **< 250W**: Green (efficient)
  - 🟡 **250–400W**: Yellow (moderate)
  - 🔴 **≥ 400W**: Red (high draw)

## 🛡️ Safety & Protection

- **Temperature Protection**: Configurable max CPU/GPU temperature thresholds with automatic safety pauses.
- **Crash Logger**: All unhandled exceptions are captured with full stack traces, environment info, and process diagnostics written to `%LOCALAPPDATA%\MoneroMiner\crash.log`.
- **Idempotent Resource Cleanup**: Prevents double-free and use-after-free crashes by tracking cleanup state per worker.
- **Null-Safe UI**: Guards against XAML-loading race conditions that could cause startup crashes.

## 🏗️ Project Structure

```
MoneroMiner/
├── App.xaml.cs                  # Application entry point, global exception handlers
├── MainWindow.xaml              # WPF dashboard UI with GPU settings panel
├── MainWindow.xaml.cs           # Dashboard logic, auto-detect handler, live stats
├── Models/
│   ├── GpuInfo.cs               # GPU specs, capability tiers, auto-detection presets
│   ├── MiningConfig.cs          # Serialized miner configuration
│   ├── MiningStats.cs           # Real-time mining statistics
│   ├── PoolWork.cs              # Mining pool job structure
│   └── ResourceLimits.cs        # CPU/GPU limits and temperature thresholds
├── Mining/
│   ├── GpuDetector.cs           # WMI + CUDA GPU auto-detection engine
│   ├── ConfigHelper.cs          # Configuration save/load helpers
│   ├── CrashLogger.cs           # Centralized crash reporting with diagnostics
│   ├── DualMiningManager.cs     # Orchestrates simultaneous XMR + KAS mining
│   ├── Logger.cs                # Miner daily log writer
│   ├── MiningManager.cs         # Single-coin mining orchestrator
│   ├── MiningWorker.cs          # CPU mining worker (RandomX)
│   ├── PoolClient.cs            # Stratum pool protocol client
│   ├── ResourceMonitor.cs       # CPU/GPU performance & power telemetry
│   └── Cuda/
│       ├── CudaDriver.cs        # CUDA P/Invoke bindings (nvcuda.dll)
│       ├── GpuComputeEngine.cs  # GPU kernel execution engine (PTX)
│       ├── GpuMiningWorker.cs   # GPU mining worker with idempotent cleanup
│       └── NvmlDriver.cs        # NVML P/Invoke bindings (nvml.dll) for power/temp
```

## ⚠️ Requirements

- **OS**: Windows 10 or 11 (64-bit)
- **CPU**: Multi-core processor (AVX2 support recommended for better hash rates)
- **GPU** (optional): NVIDIA GPU with Compute Capability 5.0+ (Maxwell or newer). NVML support for power monitoring.
- **RAM**: 2GB available
- **Network**: Stable internet connection (standard firewall permissions for mining pool ports)

## 🛡️ Security & Privacy

- This application does not store your private keys.
- All connections are made directly to the mining pools you specify.
- Source code is provided for transparency.
- Crash logs are stored locally at `%LOCALAPPDATA%\MoneroMiner\` and never transmitted.

---
**Happy Mining! 🚀**
_Version 2.1.0 (Windows GUI Edition)_