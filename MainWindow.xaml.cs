using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using MoneroMining.Mining;
using MoneroMining.Mining.Cuda;
using MoneroMining.Models;
using MoneroMining.Wallet;
using MColor = System.Windows.Media.Color;
using Forms = System.Windows.Forms;

namespace MoneroMining;

public partial class MainWindow : Window
{
    private readonly UiLogger _logger;
    private readonly DualMiningManager _miningManager;
    private readonly MoneroWalletClient _walletClient;
    private readonly DispatcherTimer _statsTimer;
    private readonly Stopwatch _miningUptime;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private bool _isMining;
    private bool _exiting;
    private bool _isClosingToTray;
    private DaemonProcessManager? _standaloneDaemonManager;
    private CancellationTokenSource? _resourceMonitorCts;
    private Task? _resourceMonitorTask;

    public MainWindow()
    {
        InitializeComponent();

        _logger = new UiLogger(this);

        // Try to load saved config, fall back to defaults
        try
        {
            ConfigHelper.LoadSavedConfig(this);
        }
        catch
        {
            // Use XAML defaults
        }

        _miningManager = new DualMiningManager(_logger);
        _walletClient = new MoneroWalletClient();
        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statsTimer.Tick += OnStatsTick;
        _miningUptime = new Stopwatch();

        // Initialize system tray
        InitializeTrayIcon();

        // Initialize hardware info display
        TxtCpuInfo.Text = $"{Environment.ProcessorCount} logical cores detected";
        TxtThreadCount.Text = (Environment.ProcessorCount / 2).ToString();
        TxtThreadCount.Tag = TxtThreadCount.Text;

        // Auto-detect wallet from monero-wallet-gui if possible
        _ = AutoDetectWalletAsync();
    }

    private void InitializeTrayIcon()
    {
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(
                System.Reflection.Assembly.GetExecutingAssembly().Location),
            Visible = false,
            Text = "Monero Miner"
        };

        // Create context menu
        var contextMenu = new System.Windows.Forms.ContextMenuStrip();

        var showItem = new System.Windows.Forms.ToolStripMenuItem("Show");
        showItem.Click += (s, e) =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        };
        contextMenu.Items.Add(showItem);

        contextMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

        var exitItem = new System.Windows.Forms.ToolStripMenuItem("Exit");
        exitItem.Click += (s, e) =>
        {
            _exiting = true;
            _trayIcon!.Visible = false;
            _trayIcon.Dispose();
            Close();
        };
        contextMenu.Items.Add(exitItem);

        _trayIcon.ContextMenuStrip = contextMenu;

        // Double-click restores window
        _trayIcon.MouseDoubleClick += (s, e) =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        };
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);

        if (WindowState == WindowState.Minimized && _trayIcon != null)
        {
            Hide();
            _trayIcon.Visible = true;
            _trayIcon.ShowBalloonTip(1000, "Monero Miner",
                "Mining continues in background", System.Windows.Forms.ToolTipIcon.Info);
        }
    }

    private async Task AutoDetectWalletAsync()
    {
        try
        {
            var walletInfo = await _walletClient.GetWalletInfoAsync();
            if (walletInfo != null && !string.IsNullOrWhiteSpace(walletInfo.Address))
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    TxtWalletAddress.Text = walletInfo.Address;
                    if (walletInfo.Balance > 0)
                        TxtBalance.Text = $"Balance: {walletInfo.Balance / 1_000_000_000_000.0:F6} XMR";
                    AppendLog($"Auto-detected Monero wallet: {walletInfo.Address[..8]}...", "#A6E3A1");
                });
            }
        }
        catch
        {
            // Not critical — user can type address manually
        }
    }

    public void MiningMode_Changed(object sender, RoutedEventArgs e)
    {
        if (GroupPoolSettings == null || GroupSoloSettings == null)
            return;

        bool isPool = RbPoolMining.IsChecked == true;
        GroupPoolSettings.Visibility = isPool ? Visibility.Visible : Visibility.Collapsed;
        GroupSoloSettings.Visibility = isPool ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BtnStart_Click(object sender, RoutedEventArgs e)
    {
        // Use fire-and-forget with proper exception logging
        var task = BtnStart_ClickAsync();
        // Attach continuation to capture any unhandled exceptions
        task.ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                var ex = t.Exception?.GetBaseException() ?? t.Exception;
                CrashLogger.LogCrashAuto(ex ?? new Exception("Unknown error in BtnStart_ClickAsync"));
                AppendLog($"CRITICAL ERROR: Mining start failed - {ex?.Message}", "#F38BA8");
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private async Task BtnStart_ClickAsync()
    {
        try
        {
            // Build config from UI
            var config = BuildConfigFromUi();

            var (valid, error) = config.Validate();
            if (!valid)
            {
                System.Windows.MessageBox.Show(error, "Configuration Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SetMiningUiState(true);
            AppendLog("═══════ Starting Monero Mining ═══════", "#89B4FA");

            var mode = config.SoloMining ? "SOLO" : "POOL";
            AppendLog($"Mode: {mode} mining", "#CDD6F4");
            AppendLog($"Pool: {config.PoolAddress}:{config.PoolPort}", "#A6ADC8");
            AppendLog($"Wallet: {config.WalletAddress[..8]}...{config.WalletAddress[^6..]}", "#A6ADC8");
            AppendLog($"CPU threads: {config.ThreadCount}", "#A6ADC8");
            if (config.GpuEnabled)
                AppendLog("GPU mining: enabled (CUDA)", "#A6ADC8");

            var dualConfig = new DualMiningConfig
            {
                MoneroEnabled = true,
                KaspaEnabled = false,
                MoneroConfig = config,
                GpuEnabled = config.GpuEnabled,
                GpuForMonero = true,
                GpuDeviceIndex = config.GpuDeviceIndex,
                ResourceLimits = new ResourceLimits
                {
                    CpuUsageLimit = (int)SldCpuLimit.Value,
                    GpuUsageLimit = 80,
                    GpuIntensity = config.GpuIntensity,
                    EnableCpuThrottling = true,
                    EnableTemperatureProtection = ChkTempProtection.IsChecked == true,
                    MaxCpuTemperatureC = int.TryParse(TxtMaxCpuTemp.Text, out var cpuT) ? cpuT : 85,
                    MaxGpuTemperatureC = int.TryParse(TxtMaxGpuTemp.Text, out var gpuT) ? gpuT : 80,
                    EnableSafetyPause = ChkTempProtection.IsChecked == true,
                    SafetyPauseDurationSec = 30,
                    MaxSafetyPauses = 5,
                    TemperatureCheckIntervalSec = 2
                }
            };

            _miningUptime.Restart();
            _isMining = true;
            _statsTimer.Start();

            // Start background resource monitor task
            _resourceMonitorCts = new CancellationTokenSource();
            _resourceMonitorTask = MonitorResourcesAsync(_resourceMonitorCts.Token);

            await _miningManager.StartMiningAsync(dualConfig);
        }
        catch (Exception ex)
        {
            CrashLogger.LogCrashAuto(ex);
            AppendLog($"ERROR: {ex.Message}", "#F38BA8");
            AppendLog($"Stack trace: {ex.StackTrace}", "#F38BA8");
            SetMiningUiState(false);
            _isMining = false;
            // DO NOT re-throw: this would crash the UI thread. The error is already logged.
        }
    }

    private async void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _statsTimer.Stop();
            _miningUptime.Stop();
            _isMining = false;
            
            // Stop background resource monitor
            _resourceMonitorCts?.Cancel();
            if (_resourceMonitorTask != null)
            {
                try { await _resourceMonitorTask; }
                catch (OperationCanceledException) { }
            }

            SetMiningUiState(false);

            AppendLog("Stopping mining...", "#F9E2AF");
            await _miningManager.StopMiningAsync();
            AppendLog("═══ Mining stopped ═══", "#F38BA8");
        }
        catch (Exception ex)
        {
            AppendLog($"Error stopping: {ex.Message}", "#F38BA8");
        }
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        LogOutput.Document.Blocks.Clear();
    }

    /// <summary>
    /// Launches monerod independently (without starting mining) using the configured
    /// executable path and data directory from the solo mining settings.
    /// </summary>
    private async void BtnLaunchDaemon_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string exePath = TxtDaemonPath.Text.Trim();
            if (string.IsNullOrWhiteSpace(exePath))
            {
                System.Windows.MessageBox.Show(
                    "Please enter the path to monerod.exe in the 'Daemon Executable Path' field first.",
                    "Daemon Path Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var daemonConfig = ParseDaemonConfig();
            BtnLaunchDaemon.IsEnabled = false;
            BtnLaunchDaemon.Content = "Wait...";
            AppendLog("Launching monerod daemon...", "#89B4FA");

            // Dispose any previous standalone daemon manager
            _standaloneDaemonManager?.Dispose();
            _standaloneDaemonManager = new DaemonProcessManager(daemonConfig, "Monero", _logger);

            var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            bool started = await Task.Run(() => _standaloneDaemonManager.StartDaemonIfNeededAsync(cts.Token));

            if (started)
            {
                AppendLog($"Daemon started successfully on {daemonConfig.Address}:{daemonConfig.Port}.", "#A6E3A1");
                AppendLog($"Blockchain data directory: {daemonConfig.DataDirectory ?? "(default)"}", "#A6ADC8");
                AppendLog("You can now start solo mining — the daemon is already running.", "#CDD6F4");
                TxtStatus.Text = $"Daemon running on {daemonConfig.Address}:{daemonConfig.Port}";
            }
            else
            {
                AppendLog("Failed to start daemon. Check that the executable path is correct.", "#F38BA8");
                _standaloneDaemonManager?.Dispose();
                _standaloneDaemonManager = null;
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Error launching daemon: {ex.Message}", "#F38BA8");
            _standaloneDaemonManager?.Dispose();
            _standaloneDaemonManager = null;
        }
        finally
        {
            BtnLaunchDaemon.IsEnabled = true;
            BtnLaunchDaemon.Content = "Launch";
        }
    }

    private void OnStatsTick(object? sender, EventArgs e)
    {
        if (!_isMining) return;

        try
        {
            // NOTE: Resource monitoring now runs on a background thread.
            // We only read the cached values here; no blocking WMI calls on UI thread.

            var stats = _miningManager.CombinedStats;
            var moneroStats = _miningManager.MoneroStats;
            var resources = _miningManager.ResourceMonitor;
            var config = _miningManager.CurrentConfig;
            var limits = config.ResourceLimits;

            // Hashrate
            TxtHashrate.Text = FormatHashRate((long)moneroStats.HashRate);

            // Shares
            TxtShares.Text = moneroStats.TotalShares.ToString();

            // Uptime
            TxtUptime.Text = _miningUptime.Elapsed.ToString(@"hh\:mm\:ss");

            // Power (CPU estimated + GPU NVML-measured)
            float systemPower = resources.CombinedPower;
            bool hasGpuPower = resources.CurrentGpuPower > 0;
            TxtPower.Text = systemPower > 0 ? $"{systemPower:F0} W" : "-- W";
            TxtPower.ToolTip = hasGpuPower
                ? $"CPU (est): {resources.EstimatedCpuPower:F0} W  |  GPU: {resources.CurrentGpuPower:F0} W"
                : $"CPU (est): {resources.EstimatedCpuPower:F0} W  |  GPU: not available";
            // Color-code power: green < 150W, yellow 150–300W, red > 300W
            TxtPower.Foreground = systemPower > 300
                ? System.Windows.Media.Brushes.Red
                : systemPower > 150
                    ? System.Windows.Media.Brushes.Orange
                    : new SolidColorBrush(MColor.FromRgb(166, 227, 161)); // A6E3A1 green

            // CPU
            TxtCpuUsage.Text = $"{resources.CurrentCpuUsage:F0}%";
            var cpuTemp = resources.CurrentCpuTemperature;
            TxtCpuTemp.Text = cpuTemp > 0 ? $"{cpuTemp:F0}°C" : "--°C";
            // Color-code CPU temp: green < 85% of max, yellow 85-100%, red >= max
            float cpuMaxTemp = limits.MaxCpuTemperatureC > 0 ? (float)limits.MaxCpuTemperatureC : 85f;
            TxtCpuTemp.Foreground = cpuTemp > 0 && cpuTemp >= cpuMaxTemp
                ? System.Windows.Media.Brushes.Red
                : cpuTemp > 0 && cpuTemp >= cpuMaxTemp * 0.85f
                    ? System.Windows.Media.Brushes.Orange
                    : cpuTemp > 0
                        ? new SolidColorBrush(MColor.FromRgb(166, 227, 161))
                        : System.Windows.Media.Brushes.White;

            // GPU
            TxtGpuUsage.Text = $"{resources.CurrentGpuUsage:F0}%";
            TxtGpuUsage.Foreground = resources.CurrentGpuUsage > 80
                ? System.Windows.Media.Brushes.Orange
                : System.Windows.Media.Brushes.White;
            var gpuTemp = resources.CurrentGpuTemperature;
            TxtGpuTemp.Text = gpuTemp > 0 ? $"{gpuTemp:F0}°C" : "--°C";
            // Color-code GPU temp: green < 85% of max, yellow 85-100%, red >= max
            float gpuMaxTemp = limits.MaxGpuTemperatureC > 0 ? (float)limits.MaxGpuTemperatureC : 80f;
            TxtGpuTemp.Foreground = gpuTemp > 0 && gpuTemp >= gpuMaxTemp
                ? System.Windows.Media.Brushes.Red
                : gpuTemp > 0 && gpuTemp >= gpuMaxTemp * 0.85f
                    ? System.Windows.Media.Brushes.Orange
                    : gpuTemp > 0
                        ? new SolidColorBrush(MColor.FromRgb(166, 227, 161))
                        : System.Windows.Media.Brushes.White;

            // Threads
            TxtActiveThreads.Text = moneroStats.ActiveThreads.ToString();

            // Status
            var mode = config.MoneroConfig.SoloMining ? "SOLO" : "POOL";
            var gpuStatus = _miningManager.IsGpuAvailable ? " + GPU" : "";
            TxtStatus.Text = $"Mining ({mode}{gpuStatus}) — {moneroStats.ActiveThreads} threads active";

            // Pool/solo status
            if (config.MoneroConfig.SoloMining)
                TxtPoolStatus.Text = "Solo mining (daemon)";
            else
                TxtPoolStatus.Text = $"{config.MoneroConfig.PoolAddress}";
        }
        catch
        {
            // Silently ignore transient UI update errors
        }
    }

    /// <summary>
    /// Background task that updates resource metrics and temperatures without blocking the UI thread.
    /// Runs every 2 seconds to avoid overwhelming WMI queries.
    /// </summary>
    private async Task MonitorResourcesAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _isMining)
            {
                try
                {
                    // Run resource updates on thread pool to avoid blocking UI
                    await Task.Run(() =>
                    {
                        _miningManager.ResourceMonitor.UpdateMetrics();
                        _miningManager.ResourceMonitor.UpdateTemperatures();
                    }, ct);

                    // Update every 2 seconds (WMI can be slow)
                    await Task.Delay(2000, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError($"Error in resource monitor background task: {ex.Message}");
        }
    }

    private MiningConfig BuildConfigFromUi()
    {
        return new MiningConfig
        {
            SoloMining = RbSoloMining.IsChecked == true,
            PoolMining = RbPoolMining.IsChecked == true,
            WalletAddress = TxtWalletAddress.Text.Trim(),
            PoolAddress = TxtPoolAddress.Text.Trim(),
            PoolPort = int.TryParse(TxtPoolPort.Text, out var port) ? port : 3333,
            WorkerName = TxtWorkerName.Text.Trim(),
            ThreadCount = int.TryParse(TxtThreadCount.Text, out var threads) ? threads : 4,
            GpuEnabled = ChkGpuEnabled.IsChecked == true,
            GpuDeviceIndex = int.TryParse(TxtGpuDeviceIndex.Text, out var gpuIdx) ? gpuIdx : 0,
            GpuIntensity = (int)SldGpuIntensity.Value,
            Daemon = RbSoloMining.IsChecked == true
                ? ParseDaemonConfig()
                : null
        };
    }

    private void SetMiningUiState(bool mining)
    {
        BtnStart.IsEnabled = !mining;
        BtnStop.IsEnabled = mining;
        RbPoolMining.IsEnabled = !mining;
        RbSoloMining.IsEnabled = !mining;
        TxtWalletAddress.IsEnabled = !mining;
        TxtPoolAddress.IsEnabled = !mining;
        TxtPoolPort.IsEnabled = !mining;
        TxtWorkerName.IsEnabled = !mining;
        TxtPoolPassword.IsEnabled = !mining;
        TxtThreadCount.IsEnabled = !mining;
        SldCpuLimit.IsEnabled = !mining;
        ChkGpuEnabled.IsEnabled = !mining;
        TxtGpuDeviceIndex.IsEnabled = !mining;
        SldGpuIntensity.IsEnabled = !mining;
        TxtDaemonUrl.IsEnabled = !mining;
        ChkAutoStartDaemon.IsEnabled = !mining;
        TxtDaemonPath.IsEnabled = !mining;
        TxtDataDirectory.IsEnabled = !mining;
        ChkTempProtection.IsEnabled = !mining;
        TxtMaxCpuTemp.IsEnabled = !mining;
        TxtMaxGpuTemp.IsEnabled = !mining;

        if (!mining)
        {
            _statsTimer.Stop();
            TxtHashrate.Text = "0 H/s";
            TxtShares.Text = "0";
            TxtUptime.Text = "00:00:00";
            TxtCpuUsage.Text = "0%";
            TxtGpuUsage.Text = "0%";
            TxtActiveThreads.Text = "0";
            TxtStatus.Text = "Ready - Configure your settings and click Start Mining";
            TxtPoolStatus.Text = "";
        }
    }

    /// <summary>
    /// Thread-safe log append that can be called from any thread.
    /// Dispatches to the UI thread automatically.
    /// </summary>
    public void AppendLog(string message, string colorHex = "#A6ADC8")
    {
        Dispatcher.InvokeAsync(() =>
        {
            try
            {
                var paragraph = new Paragraph { Margin = new Thickness(0), LineHeight = 2 };
                var run = new Run($"[{DateTime.Now:HH:mm:ss}] {message}")
                {
                    Foreground = new BrushConverter().ConvertFromString(colorHex) as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray
                };
                paragraph.Inlines.Add(run);
                LogOutput.Document.Blocks.Add(paragraph);

                // Auto-scroll to bottom
                LogOutput.ScrollToEnd();

                // Limit log to ~1000 lines to prevent memory issues
                while (LogOutput.Document.Blocks.Count > 1000)
                    LogOutput.Document.Blocks.Remove(LogOutput.Document.Blocks.FirstBlock);
            }
            catch
            {
                // Silently ignore log display errors
            }
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Builds a DaemonConfig from the solo-mining UI fields, properly parsing
    /// the daemon URL (e.g. http://127.0.0.1:18081 or 127.0.0.1:18081)
    /// into separate Address and Port values.
    /// </summary>
    private DaemonConfig ParseDaemonConfig()
    {
        const int defaultPort = 18081;
        string rawUrl = TxtDaemonUrl.Text.Trim();

        // Ensure the string has a scheme so Uri can parse it
        if (!rawUrl.Contains("://"))
            rawUrl = "http://" + rawUrl;

        string address;
        int port;

        if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            address = uri.Host;
            port = uri.Port > 0 ? uri.Port : defaultPort;
        }
        else if (rawUrl.Contains(':'))
        {
            // Fallback: treat as host:port
            var lastColon = rawUrl.LastIndexOf(':');
            address = rawUrl[..lastColon];
            if (address.Contains("://"))
                address = address[(address.IndexOf("://") + 3)..];
            var portStr = rawUrl[(lastColon + 1)..];
            if (!int.TryParse(portStr, out port) || port <= 0 || port > 65535)
                port = defaultPort;
        }
        else
        {
            address = rawUrl;
            port = defaultPort;
        }

        return new DaemonConfig
        {
            Address = address,
            Port = port,
            AutoStartDaemon = ChkAutoStartDaemon.IsChecked == true,
            DaemonExecutablePath = TxtDaemonPath.Text.Trim(),
            DataDirectory = TxtDataDirectory.Text.Trim()
        };
    }

    private static string FormatHashRate(long hashesPerSecond)
    {
        return hashesPerSecond switch
        {
            >= 1_000_000_000 => $"{hashesPerSecond / 1_000_000_000.0:F2} GH/s",
            >= 1_000_000 => $"{hashesPerSecond / 1_000_000.0:F2} MH/s",
            >= 1_000 => $"{hashesPerSecond / 1_000.0:F2} KH/s",
            _ => $"{hashesPerSecond} H/s"
        };
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // If already closing from the Exit menu or ExitApplicationInternal, let it through
        if (_isClosingToTray || _exiting)
        {
            base.OnClosing(e);
            return;
        }

        // Cancel the default close
        e.Cancel = true;

        // Show custom dialog with 3 clearly-labeled buttons
        var choice = ShowCloseDialog();

        switch (choice)
        {
            case "close":
                // Close the application
                _isClosingToTray = true;
                _ = ExitApplicationInternal();
                break;

            case "background":
                // Minimize to system tray
                HideToTray();
                break;

            case "cancel":
            default:
                // Stay — do nothing
                break;
        }

        base.OnClosing(e);
    }

    /// <summary>
    /// Shows a custom WPF dialog with three buttons:
    /// "Close application", "Run in Background", and "Cancel".
    /// Returns "close", "background", or "cancel".
    /// </summary>
    private string ShowCloseDialog()
    {
        var dialog = new Window
        {
            Title = "Monero Miner",
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = IsLoaded || Visibility == Visibility.Visible ? this : null,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.ToolWindow,
            ShowInTaskbar = false,
            Background = new SolidColorBrush(MColor.FromRgb(0x1E, 0x1E, 0x1E)),
            Foreground = System.Windows.Media.Brushes.White,
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI")
        };

        var result = "cancel"; // default

        var buttonPanel = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(20)
        };

        // "Close application" button (red)
        var btnClose = new System.Windows.Controls.Button
        {
            Content = "Close application",
            Width = 130,
            Height = 36,
            Margin = new Thickness(6),
            Background = new SolidColorBrush(MColor.FromRgb(0xDC, 0x35, 0x45)),
            Foreground = System.Windows.Media.Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13
        };
        btnClose.Click += (_, _) =>
        {
            result = "close";
            dialog.Close();
        };
        buttonPanel.Children.Add(btnClose);

        // "Run in Background" button (blue)
        var btnBg = new System.Windows.Controls.Button
        {
            Content = "Run in Background",
            Width = 130,
            Height = 36,
            Margin = new Thickness(6),
            Background = new SolidColorBrush(MColor.FromRgb(0x00, 0x7A, 0xCC)),
            Foreground = System.Windows.Media.Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13
        };
        btnBg.Click += (_, _) =>
        {
            result = "background";
            dialog.Close();
        };
        buttonPanel.Children.Add(btnBg);

        // "Cancel" button (gray)
        var btnCancel = new System.Windows.Controls.Button
        {
            Content = "Cancel",
            Width = 80,
            Height = 36,
            Margin = new Thickness(6),
            Background = new SolidColorBrush(MColor.FromRgb(0x55, 0x55, 0x55)),
            Foreground = new SolidColorBrush(MColor.FromRgb(0xCC, 0xCC, 0xCC)),
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            FontSize = 13
        };
        btnCancel.Click += (_, _) =>
        {
            result = "cancel";
            dialog.Close();
        };
        buttonPanel.Children.Add(btnCancel);

        dialog.Content = buttonPanel;
        dialog.ShowDialog();

        return result;
    }

    /// <summary>
    /// Minimizes the window to the system tray (notification area).
    /// Mining continues while the window is hidden.
    /// </summary>
    private void HideToTray()
    {
        if (_trayIcon != null)
            _trayIcon.Visible = true;
        Hide();
        _logger.LogInfo("Application minimized to system tray. Mining continues in background.");
    }

    /// <summary>
    /// Internal exit without re-triggering OnClosing.
    /// </summary>
    private async Task ExitApplicationInternal()
    {
        try
        {
            _exiting = true;

            if (_isMining && _miningManager != null)
                await _miningManager.StopMiningAsync();
        }
        catch { }

        // Stop standalone daemon if we launched one
        try
        {
            _standaloneDaemonManager?.StopDaemonIfNeeded();
            _standaloneDaemonManager?.Dispose();
            _standaloneDaemonManager = null;
        }
        catch { }

        _statsTimer?.Stop();

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        // Save config for next session
        try
        {
            ConfigHelper.SaveConfigToFile(BuildConfigFromUi());
        }
        catch { }

        await Dispatcher.BeginInvoke(() => System.Windows.Application.Current.Shutdown());
    }

    protected override void OnClosed(EventArgs e)
    {
        // Cleanup already handled by ExitApplicationInternal or explicit exit flow.
        // This is a safety net for any edge case where OnClosed fires without
        // ExitApplicationInternal having been called first.
        try
        {
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }

            _miningManager?.Dispose();
            _walletClient?.Dispose();
        }
        catch
        {
            // Prevent crash during shutdown
        }

        base.OnClosed(e);
    }
}

/// <summary>
/// Logger implementation that routes messages to the MainWindow's log display.
/// </summary>
internal class UiLogger : ILogger
{
    private readonly MainWindow _window;

    public UiLogger(MainWindow window)
    {
        _window = window;
    }

    public void LogInfo(string message) => _window.AppendLog(message, "#CDD6F4");
    public void LogWarning(string message) => _window.AppendLog(message, "#F9E2AF");
    public void LogError(string message) => _window.AppendLog(message, "#F38BA8");
    public void LogDebug(string message) => _window.AppendLog(message, "#585B70");
}