namespace NonSteamLauncher;

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error
}

public class Logger
{
    // Size-based rotation: nonsteamlauncher.log plus .1/.2/.3, so the log never grows past ~20 MB.
    public const long MaxLogBytes = 5 * 1024 * 1024;
    public const int MaxRotatedFiles = 3;

    private readonly bool _verbose;
    private readonly string _logFilePath;
    private readonly object _lock = new();

    public Logger(bool verbose)
    {
        _verbose = verbose;

        string logDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NonSteamLauncher");

        try
        {
            Directory.CreateDirectory(logDir);
            _logFilePath = Path.Combine(logDir, "nonsteamlauncher.log");
        }
        catch
        {
            _logFilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "nonsteamlauncher.log");
        }
    }

    public string LogFilePath => _logFilePath;

    public void LogDebug(string message)
    {
        if (_verbose)
        {
            Log(LogLevel.Debug, message);
        }
    }

    public void LogInfo(string message)
    {
        Log(LogLevel.Info, message);
    }

    public void LogWarning(string message)
    {
        Log(LogLevel.Warning, message);
    }

    public void LogError(string message)
    {
        Log(LogLevel.Error, message);
    }

    private void Log(LogLevel level, string message)
    {
        var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        var levelString = level switch
        {
            LogLevel.Debug => "[DEBUG]",
            LogLevel.Info => "[INFO ]",
            LogLevel.Warning => "[WARN ]",
            LogLevel.Error => "[ERROR]",
            _ => "[LOG  ]"
        };

        var line = $"{timestamp} {levelString} {message}";

        // Write to Console (if console exists)
        try
        {
            var originalColor = Console.ForegroundColor;
            Console.ForegroundColor = level switch
            {
                LogLevel.Debug => ConsoleColor.DarkGray,
                LogLevel.Info => ConsoleColor.Cyan,
                LogLevel.Warning => ConsoleColor.Yellow,
                LogLevel.Error => ConsoleColor.Red,
                _ => originalColor
            };
            Console.WriteLine(line);
            Console.ForegroundColor = originalColor;
        }
        catch
        {
            // Ignore in WinExe mode
        }

        // Write to Log File
        try
        {
            lock (_lock)
            {
                RotateIfNeeded(_logFilePath);
                File.AppendAllText(_logFilePath, line + Environment.NewLine);
            }
        }
        catch
        {
            // Ignore file write errors
        }
    }

    /// <summary>
    /// Moves the log to .1 (and .1 to .2, and so on) once it reaches <see cref="MaxLogBytes"/>,
    /// dropping the oldest copy. Several processes share this file, so a lost race is simply ignored.
    /// </summary>
    public static void RotateIfNeeded(string logFilePath)
    {
        try
        {
            var info = new FileInfo(logFilePath);
            if (!info.Exists || info.Length < MaxLogBytes)
                return;

            for (var i = MaxRotatedFiles; i >= 1; i--)
            {
                var src = i == 1 ? logFilePath : $"{logFilePath}.{i - 1}";
                var dst = $"{logFilePath}.{i}";
                if (File.Exists(src))
                    File.Move(src, dst, overwrite: true);
            }
        }
        catch
        {
            // Another process rotated or holds the file: keep appending.
        }
    }
}

