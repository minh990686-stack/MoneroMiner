using System.IO;
using System.Text.Json;
using MoneroMining.Models;

namespace MoneroMining.Mining;

/// <summary>
/// Provides methods to persist and retrieve the <see cref="AppConfig"/> used by the application.
/// The configuration is stored in the user's local application data folder under
/// "MoneroMiner\config.json". If the file does not exist a new default config is created.
/// </summary>
public static class ConfigHelper
{
    private static readonly string ConfigDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MoneroMiner");

    private static readonly string ConfigPath = Path.Combine(ConfigDirectory, "config.json");

    /// <summary>
    /// Loads the configuration from disk. If the file cannot be read or deserialized,
    /// a fresh <see cref="AppConfig"/> instance is returned.
    /// </summary>
    public static AppConfig LoadConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath))
                return new AppConfig();

            var json = File.ReadAllText(ConfigPath);
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var cfg = JsonSerializer.Deserialize<AppConfig>(json, options);
            return cfg ?? new AppConfig();
        }
        catch (Exception ex)
        {
            // If anything goes wrong we fall back to defaults
            LogToFile($"Failed to load config: {ex.Message}");
            return new AppConfig();
        }
    }

    /// <summary>
    /// Persists the supplied configuration to disk, creating the directory if needed.
    /// </summary>
    public static void SaveConfig(AppConfig config)
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            var options = new JsonSerializerOptions { WriteIndented = true };
            var json = JsonSerializer.Serialize(config, options);
            File.WriteAllText(ConfigPath, json);
        }
        catch (Exception ex)
        {
            LogToFile($"Failed to save config: {ex.Message}");
        }
    }

    /// <summary>
    /// Load saved config and populate the MainWindow's UI controls.
    /// Reads from the saved AppConfig and maps fields to WPF elements.
    /// </summary>
    public static void LoadSavedConfig(MainWindow window)
    {
        var cfg = LoadConfig();

        window.Dispatcher.Invoke(() =>
        {
            // Mining mode
            if (cfg.SoloMining)
            {
                window.RbSoloMining.IsChecked = true;
                window.RbPoolMining.IsChecked = false;
            }
            else
            {
                window.RbPoolMining.IsChecked = true;
                window.RbSoloMining.IsChecked = false;
            }

            // Wallet
            if (!string.IsNullOrWhiteSpace(cfg.WalletAddress))
                window.TxtWalletAddress.Text = cfg.WalletAddress;

            // Pool settings
            if (!string.IsNullOrWhiteSpace(cfg.PoolAddress))
                window.TxtPoolAddress.Text = cfg.PoolAddress;
            if (cfg.PoolPort > 0)
                window.TxtPoolPort.Text = cfg.PoolPort.ToString();
            if (!string.IsNullOrWhiteSpace(cfg.WorkerName))
                window.TxtWorkerName.Text = cfg.WorkerName;
            if (!string.IsNullOrWhiteSpace(cfg.PoolPassword))
                window.TxtPoolPassword.Text = cfg.PoolPassword;

            // Solo/daemon settings
            if (!string.IsNullOrWhiteSpace(cfg.DaemonUrl))
                window.TxtDaemonUrl.Text = cfg.DaemonUrl;
            window.ChkAutoStartDaemon.IsChecked = cfg.AutoStartDaemon;
            if (!string.IsNullOrWhiteSpace(cfg.DaemonPath))
                window.TxtDaemonPath.Text = cfg.DaemonPath;
            if (!string.IsNullOrWhiteSpace(cfg.DataDirectory))
                window.TxtDataDirectory.Text = cfg.DataDirectory;

            // Hardware
            if (cfg.ThreadCount >= 1)
            {
                window.TxtThreadCount.Text = cfg.ThreadCount.ToString();
                window.TxtThreadCount.Tag = cfg.ThreadCount.ToString();
            }
            if (cfg.CpuLimit >= 10 && cfg.CpuLimit <= 95)
                window.SldCpuLimit.Value = cfg.CpuLimit;

            // GPU
            window.ChkGpuEnabled.IsChecked = cfg.GpuEnabled;
            window.TxtGpuDeviceIndex.Text = cfg.GpuDeviceIndex.ToString();
            if (cfg.GpuIntensity >= 10 && cfg.GpuIntensity <= 100)
                window.SldGpuIntensity.Value = cfg.GpuIntensity;

            // Temperature
            window.ChkTempProtection.IsChecked = cfg.EnableTempProtection;
            if (cfg.MaxCpuTemp > 0)
                window.TxtMaxCpuTemp.Text = cfg.MaxCpuTemp.ToString();
            if (cfg.MaxGpuTemp > 0)
                window.TxtMaxGpuTemp.Text = cfg.MaxGpuTemp.ToString();

            // Toggle mining mode visibility
            window.MiningMode_Changed(null!, null!);
        });
    }

    /// <summary>
    /// Save a MiningConfig to the AppConfig format and persist to disk.
    /// </summary>
    public static void SaveConfigToFile(MiningConfig miningConfig)
    {
        var appConfig = new AppConfig
        {
            SoloMining = miningConfig.SoloMining,
            WalletAddress = miningConfig.WalletAddress,
            PoolAddress = miningConfig.PoolAddress,
            PoolPort = miningConfig.PoolPort,
            WorkerName = miningConfig.WorkerName,
            PoolPassword = "",
            DaemonUrl = miningConfig.Daemon?.BaseUrl ?? "http://127.0.0.1:18081",
            AutoStartDaemon = miningConfig.Daemon?.AutoStartDaemon ?? false,
            DaemonPath = miningConfig.Daemon?.DaemonExecutablePath ?? "",
            DataDirectory = miningConfig.Daemon?.DataDirectory ?? "",
            ThreadCount = miningConfig.ThreadCount,
            CpuLimit = 80,
            GpuEnabled = miningConfig.GpuEnabled,
            GpuDeviceIndex = miningConfig.GpuDeviceIndex,
            GpuIntensity = miningConfig.GpuIntensity,
            EnableTempProtection = true,
            MaxCpuTemp = 85,
            MaxGpuTemp = 80
        };

        SaveConfig(appConfig);
    }

    private static void LogToFile(string message)
    {
        try
        {
            var logPath = Path.Combine(ConfigDirectory, "config.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\n");
        }
        catch { }
    }
}
