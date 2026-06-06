using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;

namespace MoneroMining.Mining;

/// <summary>
/// Provides crash logging and global exception handling for the mining application.
/// Catches unhandled exceptions, logs them to disk, and optionally shows a dialog.
/// </summary>
public static class CrashLogger
{
    private static readonly object _lock = new();
    private static string _crashLogDir = "";
    public static string LogFolderPath => _crashLogDir;
    public static string CrashLogFilePath => Path.Combine(_crashLogDir, $"crash_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");

    static CrashLogger()
    {
        _crashLogDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MoneroMiner",
            "logs");

        Directory.CreateDirectory(_crashLogDir);

        // Clean up old crash logs (keep last 20)
        CleanOldLogs();
    }

    private static void CleanOldLogs()
    {
        try
        {
            var files = Directory.GetFiles(_crashLogDir, "crash_*.log")
                .OrderByDescending(f => f)
                .Skip(20)
                .ToList();

            foreach (var file in files)
            {
                try { File.Delete(file); } catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
    }

    public static void RegisterGlobalHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
        {
            var ex = args.ExceptionObject as Exception ?? new Exception(args.ExceptionObject?.ToString());
            LogCrash("AppDomain.UnhandledException", ex);
        };

        TaskScheduler.UnobservedTaskException += (sender, args) =>
        {
            LogCrash("TaskScheduler.UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        // Handle first-chance exceptions for diagnostic logging only
        AppDomain.CurrentDomain.FirstChanceException += (sender, args) =>
        {
            // Only log certain types of first-chance exceptions (ignored if caught internally)
            if (args.Exception is OutOfMemoryException ||
                args.Exception is AccessViolationException ||
                args.Exception is StackOverflowException)
            {
                LogCrash("FirstChanceException", args.Exception);
            }
        };
    }

    public static void LogCrash(string context, Exception ex)
    {
        lock (_lock)
        {
            try
            {
                var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
                var logEntry = $@"
========================================
CRASH REPORT
========================================
Timestamp : {timestamp}
Context   : {context}
Exception : {ex.GetType().FullName}
Message   : {ex.Message}
Source    : {ex.Source}
========================================
STACK TRACE:
{ex.StackTrace}
========================================
";

                if (ex.InnerException != null)
                {
                    logEntry += $@"
INNER EXCEPTION:
Type    : {ex.InnerException.GetType().FullName}
Message : {ex.InnerException.Message}
Stack   :
{ex.InnerException.StackTrace}
========================================
";
                }

                File.AppendAllText(CrashLogFilePath, logEntry);

                Debug.WriteLine($"[CRASH] {context}: {ex.GetType().Name} - {ex.Message}");
                Debug.WriteLine(ex.StackTrace);
            }
            catch
            {
                Debug.WriteLine($"[CRASH LOG FAILED] {context}: {ex.Message}");
            }
        }
    }

    public static void LogCrashAuto(Exception ex)
    {
        var stackTrace = new StackTrace(1, true);
        var frame = stackTrace.GetFrame(0);
        var method = frame?.GetMethod();
        var context = method != null
            ? $"{method.DeclaringType?.Name}.{method.Name}"
            : "Unknown";

        LogCrash(context, ex);
    }

    public static void LogMessage(string level, string message)
    {
        lock (_lock)
        {
            try
            {
                var logFile = Path.Combine(_crashLogDir, $"app_{DateTime.Now:yyyy-MM-dd}.log");
                var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}";
                File.AppendAllText(logFile, entry);
            }
            catch { /* ignore */ }
        }
    }
}