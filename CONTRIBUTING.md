# Contributing to MoneroMiner

Thanks for your interest in contributing! This document explains how to get involved, make changes, and submit them for review.

## Code of Conduct

Be respectful, constructive, and collaborative. Treat others how you'd like to be treated.

## How to Contribute

### Reporting Issues

- **Bugs**: Open an issue on GitHub. Include your Windows version, .NET runtime version, GPU model (if applicable), and steps to reproduce.
- **Feature requests**: Describe the feature, why it's useful, and any relevant context (e.g., pool protocol changes, new GPU architectures).

### Setting Up Development Environment

1. **Install prerequisites**:
   - [.NET 10.0 SDK](https://dotnet.microsoft.com/download) (Windows Desktop workload)
   - [Visual Studio 2022](https://visualstudio.microsoft.com/) or [VS Code](https://code.visualstudio.com/) with C# extension
   - NVIDIA CUDA Toolkit (optional, for GPU mining development)

2. **Clone the repository**:
   ```bash
   git clone https://github.com/YOUR_USERNAME/MoneroMiner.git
   cd MoneroMiner
   ```

3. **Build the project**:
   ```bash
   dotnet build
   ```

4. **RandomX native library**: The project depends on `randomx.dll` for CPU mining. Build it from the [RandomX repository](https://github.com/tevador/RandomX) and place the DLL in the project root, or download a pre-built binary.

### Making Changes

1. **Fork the repository** (if you're not a collaborator).
2. **Create a feature branch**:
   ```bash
   git checkout -b feature/your-feature-name
   ```
3. **Make your changes**. Keep each commit focused and atomic.
4. **Test your changes** thoroughly:
   - Build with `dotnet build` — ensure zero errors.
   - Run pool connectivity tests if you modified network code.
   - Verify GPU auto-detection still works if you changed GPU code.
5. **Commit** with a descriptive message:
   ```bash
   git commit -m "Add feature: description of what you did"
   ```
6. **Push** your branch:
   ```bash
   git push origin feature/your-feature-name
   ```
7. **Open a Pull Request** against the `main` branch.

### Pull Request Guidelines

- **One PR = one feature/fix**. Don't bundle unrelated changes.
- **Describe what you did and why**. Link to any relevant issues.
- **Keep the diff clean**. Avoid reformatting unrelated code.
- **Update documentation** if your change affects usage, configuration, or build steps.
- **Add tests** if applicable.

### Coding Style

- **C#** (WPF application):
  - Follow standard .NET naming conventions (PascalCase for types/methods, camelCase for locals).
  - Use explicit access modifiers (`private`, `public`, `internal`).
  - Prefer `var` when the type is obvious, explicit type when it's not.
  - Use nullable reference types (already enabled in the project).
  - For P/Invoke (native interop), use `SafeHandle` or ensure proper resource cleanup.
- **XAML** (WPF UI):
  - Keep bindings clean and use the MVVM pattern where practical.
  - Avoid code-behind heavy logic; delegate to view models or managers.

### Project Structure

```
MoneroMiner/
├── App.xaml.cs                  # Entry point, global exception handlers
├── MainWindow.xaml / .cs        # Dashboard UI
├── Models/                      # Data models (Config, Stats, GPU info, etc.)
├── Mining/                      # Core mining logic
│   ├── Cuda/                    # CUDA/NVML P/Invoke and GPU compute
│   ├── MiningManager.cs         # Single-coin orchestrator
│   ├── DualMiningManager.cs     # Multi-coin orchestrator
│   ├── PoolClient.cs            # Stratum protocol
│   └── MiningWorker.cs          # CPU RandomX worker
├── Wallet/                      # Monero wallet RPC client
└── MoneroMiner.csproj           # .NET 10.0 project file
```

## License

By contributing, you agree that your contributions will be licensed under the [GNU GPL v3.0](LICENSE). This ensures all derivative works also remain open source.