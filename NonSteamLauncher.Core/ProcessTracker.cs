using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NonSteamLauncher;

public interface IProcessProvider
{
    ProcessSnapshot CaptureSnapshot();
    bool Launch(string commandOrUri);
    int GetRunningInstanceCount(string processName);
    void CloseLauncherProcesses(string launchCommand);
    void KillOverlayProcesses();
    bool FocusGameWindow(string processName) => false;
    void MinimizeLauncherWindows(string launchCommand) { }
    void FocusSteamBigPicture() { }
}

public class DefaultProcessProvider : IProcessProvider
{
    private readonly Logger _logger;
    private uint _startupGamePid;
    private long _restoreDeadline;

    public DefaultProcessProvider(Logger logger)
    {
        _logger = logger;
    }

    public ProcessSnapshot CaptureSnapshot()
    {
        RestoreMinimizedGameAtStartup();
        return ProcessSnapshot.Capture();
    }

    private void RestoreMinimizedGameAtStartup()
    {
        if (_startupGamePid == 0)
            return;
        if (Environment.TickCount64 >= _restoreDeadline)
        {
            _startupGamePid = 0;
            return;
        }

        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero)
            return;
        GetWindowThreadProcessId(foreground, out var foregroundPid);
        if (foregroundPid == _startupGamePid)
            return;
        var hwnd = FindBestTopLevelWindowForPids(new HashSet<int> { (int)_startupGamePid });
        if (hwnd == IntPtr.Zero || !IsIconic(hwnd))
            return;
        var source = GetStartupRestoreSource(foreground, foregroundPid);
        if (source == null || GetForegroundWindow() != foreground)
            return;
        BringWindowToForeground(hwnd);
        if (GetForegroundWindow() == hwnd && !IsIconic(hwnd))
        {
            _logger.LogInfo($"Restored minimized startup window (PID {_startupGamePid}) from {source}.");
            _startupGamePid = 0;
        }
    }

    private static string? GetStartupRestoreSource(IntPtr foreground, uint foregroundPid)
    {
        var className = new System.Text.StringBuilder(64);
        GetClassName(foreground, className, className.Capacity);
        if (className.ToString() is "Progman" or "WorkerW")
        {
            GetWindowThreadProcessId(GetShellWindow(), out var shellPid);
            return foregroundPid == shellPid ? "the desktop" : null;
        }
        if (className.ToString() != "SDL_app")
            return null;

        var title = new System.Text.StringBuilder(256);
        GetWindowText(foreground, title, title.Capacity);
        if (!title.ToString().Contains("Big Picture", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            using var owner = Process.GetProcessById((int)foregroundPid);
            return owner.ProcessName.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase)
                ? "Steam Big Picture" : null;
        }
        catch (ArgumentException) { return null; } // Window owner exited during the check.
        catch (InvalidOperationException) { return null; }
    }

    public bool Launch(string commandOrUri)
    {
        try
        {
            string cleanCommand = commandOrUri.Trim('"', '\'');

            // Pre-launch check: If Epic launcher is being invoked, clean up any orphaned/zombie helpers
            if (cleanCommand.Contains("epic", StringComparison.OrdinalIgnoreCase))
            {
                CleanOrphanedEpicHelpers();
            }

            _logger.LogInfo($"Launching: '{cleanCommand}'");

            var startInfo = new ProcessStartInfo
            {
                FileName = cleanCommand,
                UseShellExecute = true
            };

            if (File.Exists(cleanCommand))
            {
                string? dir = Path.GetDirectoryName(cleanCommand);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    startInfo.WorkingDirectory = dir;
                }
            }

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    startInfo = new ProcessStartInfo
                    {
                        FileName = "open",
                        Arguments = $"\"{cleanCommand}\"",
                        UseShellExecute = false
                    };
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                {
                    startInfo = new ProcessStartInfo
                    {
                        FileName = "xdg-open",
                        Arguments = $"\"{cleanCommand}\"",
                        UseShellExecute = false
                    };
                }
            }

            using var proc = Process.Start(startInfo);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Standard Process.Start failed: {ex.Message}. Trying Windows shell fallback...");

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try
                {
                    string cleanCommand = commandOrUri.Trim('"', '\'');
                    var fallbackPsi = new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = $"/c start \"\" \"{cleanCommand}\"",
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    using var fallbackProc = Process.Start(fallbackPsi);
                    return true;
                }
                catch (Exception fallbackEx)
                {
                    _logger.LogError($"Windows shell fallback also failed: {fallbackEx.Message}");
                }
            }

            _logger.LogError($"Failed to launch command/URI '{commandOrUri}': {ex.Message}");
            return false;
        }
    }

    private void CleanOrphanedEpicHelpers()
    {
        try
        {
            var mainProcs = Process.GetProcessesByName("EpicGamesLauncher");
            bool isMainRunning = mainProcs.Length > 0;
            foreach (var m in mainProcs) { m.Dispose(); }

            // If main launcher is NOT running, but background helper/service is running, clean them up
            if (!isMainRunning)
            {
                var helpers = new[]
                {
                    "EpicWebHelper",
                    "EpicOnlineServicesHost",
                    "EOSOverlayRenderer",
                    "EOSOverlayRenderer-Win64-Shipping",
                    "EOSOverlayRenderer-Win32-Shipping",
                    "EpicGamesLauncherUpdate",
                    "EpicGamesLauncherMigrate"
                };
                foreach (var h in helpers)
                {
                    var procs = Process.GetProcessesByName(h);
                    if (procs.Length > 0)
                    {
                        _logger.LogDebug($"Cleaning up orphaned helper '{h}' before launch...");
                        foreach (var p in procs)
                        {
                            try { p.Kill(entireProcessTree: true); } catch { }
                            finally { p.Dispose(); }
                        }
                        ForceKillProcessTreeWindows(h);
                    }
                }
            }
        }
        catch
        {
            // Ignore pre-launch clean errors
        }
    }

    public int GetRunningInstanceCount(string processName)
    {
        try
        {
            var processes = Process.GetProcessesByName(processName);
            int count = processes.Length;

            foreach (var p in processes)
            {
                p.Dispose();
            }

            return count;
        }
        catch
        {
            return 0;
        }
    }

    public void CloseLauncherProcesses(string launchCommand)
    {
        var targetProcesses = GetLauncherProcessNames(launchCommand);
        if (targetProcesses.Length == 0)
            return;

        // Multi-pass cleanup: launchers like Epic Preview (-installer-session-id) or EA Desktop
        // can respawn a helper or main process 0.5-1s after initial termination.
        const int maxPasses = 3;
        for (int pass = 0; pass < maxPasses; pass++)
        {
            bool killedAny = false;

            foreach (var procName in targetProcesses)
            {
                try
                {
                    var processes = Process.GetProcessesByName(procName);
                    if (processes.Length == 0)
                        continue;

                    killedAny = true;
                    foreach (var p in processes)
                    {
                        try
                        {
                            _logger.LogInfo($"Terminating launcher process '{p.ProcessName}' (PID: {p.Id})...");
                            p.Kill(entireProcessTree: true);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug($"Could not terminate process '{procName}' via Process.Kill (PID: {p.Id}): {ex.Message}");
                        }
                        finally
                        {
                            p.Dispose();
                        }
                    }

                    // Reinforce on Windows with taskkill to eliminate zombie process trees
                    ForceKillProcessTreeWindows(procName);
                }
                catch
                {
                    // Ignore process enum errors
                }
            }

            // Always do one follow-up verification pass after a short delay to catch delayed respawns
            if (pass < maxPasses - 1 && (pass == 0 || killedAny))
            {
                Thread.Sleep(750);
                continue;
            }

            if (!killedAny)
                break;
        }
    }

    private static readonly string[] OverlayProcessPrefixes = new[]
    {
        "EOSOverlayRenderer"
    };

    private readonly HashSet<int> _terminatedOverlayPids = new();

    public void KillOverlayProcesses()
    {
        try
        {
            var processes = Process.GetProcesses();
            foreach (var p in processes)
            {
                try
                {
                    string pName = p.ProcessName;
                    if (OverlayProcessPrefixes.Any(prefix => pName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (_terminatedOverlayPids.Add(p.Id))
                        {
                            _logger.LogInfo($"Disabling overlay process: '{pName}' (PID: {p.Id})...");
                        }
                        try
                        {
                            p.Kill(entireProcessTree: true);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug($"Could not kill overlay process '{pName}' (PID: {p.Id}): {ex.Message}");
                        }

                        ForceKillProcessTreeWindows(pName);
                    }
                }
                catch
                {
                    // Ignore individual process errors
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
            // Ignore process enum errors
        }
    }

    private void ForceKillProcessTreeWindows(string procName)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "taskkill",
                Arguments = $"/F /T /IM \"{procName}.exe\"",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(2000);
        }
        catch
        {
            // Ignore if taskkill fails or is not available
        }
    }

    public static string[] GetLauncherProcessNames(string launchCommand)
    {
        if (string.IsNullOrWhiteSpace(launchCommand))
            return Array.Empty<string>();

        string clean = launchCommand.Trim('"', '\'');

        if (clean.StartsWith("com.epicgames.launcher://", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("EpicGamesLauncher", StringComparison.OrdinalIgnoreCase))
        {
            return new[]
            {
                "EpicGamesLauncher",
                "EpicGamesLauncherMigrate",
                "EpicGamesLauncherSetup",
                "EpicGamesLauncherUpdate",
                "UnrealVersionSelector",
                "EpicWebHelper",
                "EpicOnlineServicesHost",
                "EpicOnlineServices",
                "EpicOnlineServicesUser",
                "EpicInstaller",
                "EOSOverlayRenderer",
                "EOSOverlayRenderer-Win64-Shipping",
                "EOSOverlayRenderer-Win32-Shipping",
                "EOSSDK-Win64-Shipping",
                "EOSSDK-Win32-Shipping",
                "CrashReportClient",
                "CrashReportClient-Win64-Shipping",
                "CrashReportClient-Win32-Shipping"
            };
        }
        if (clean.StartsWith("origin2://", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("origin://", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("eadm://", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("ea://", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("link2ea://", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("EADesktop", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("EALauncher", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("EA Games", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("Origin Games", StringComparison.OrdinalIgnoreCase) ||
            Sync.EAAppScanner.HasEAInstallerManifest(clean))
        {
            return new[]
            {
                "EADesktop",
                "EACefSubProcess",
                "EALocalHostSvc",
                "EAWebKit",
                "EALauncher",
                "EACrashReporter",
                "EAErrorReporter",
                "EACoreServer",
                "EALink",
                "Link2EA",
                "EASteamProxy",
                "Origin",
                "OriginClientService",
                "OriginWebHelperService"
            };
        }
        if (clean.StartsWith("uplay://", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("ubisoft://", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("UbisoftConnect", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("UbisoftGameLauncher", StringComparison.OrdinalIgnoreCase))
        {
            return new[] { "UbisoftConnect", "upc", "Uplay", "UplayWebCore", "UbisoftGameLauncher", "UbisoftGameLauncher64", "UplayService" };
        }
        if (clean.StartsWith("battlenet://", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("Battle.net", StringComparison.OrdinalIgnoreCase))
        {
            return new[] { "Battle.net", "Agent" };
        }
        if (clean.StartsWith("goggalaxy://", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("GalaxyClient", StringComparison.OrdinalIgnoreCase))
        {
            return new[] { "GalaxyClient", "GalaxyClientService", "GalaxyCommunication", "GalaxyOverlay", "GOG Galaxy Notifications Renderer", "GalaxyClient Helper" };
        }
        if (clean.StartsWith("xbox://", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("ms-xbl-", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("XboxGames", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("gamelaunchhelper", StringComparison.OrdinalIgnoreCase))
        {
            return new[] { "XboxPcApp", "XboxApp" };
        }

        // Direct executables (e.g., DRM-free GOG games like witcher3.exe or standalone games)
        // do not invoke a third-party store launcher, so no launcher should be closed.
        return Array.Empty<string>();
    }

    public bool FocusGameWindow(string processName)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || string.IsNullOrWhiteSpace(processName))
            return false;

        try
        {
            var pids = Process.GetProcessesByName(processName).Select(p =>
            {
                try { return p.Id; }
                finally { p.Dispose(); }
            }).ToHashSet();

            if (pids.Count == 0)
                return false;

            var hwnd = FindBestTopLevelWindowForPids(pids);
            if (hwnd == IntPtr.Zero)
                return false;

            BringWindowToForeground(hwnd);
            if (GetForegroundWindow() != hwnd || IsIconic(hwnd))
                return false;

            GetWindowThreadProcessId(hwnd, out _startupGamePid);
            _restoreDeadline = Environment.TickCount64 + 45_000;
            _logger.LogInfo($"Brought game window '{processName}' to foreground.");
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void MinimizeLauncherWindows(string launchCommand)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;

        var targetProcesses = GetLauncherProcessNames(launchCommand);
        if (targetProcesses.Length == 0)
            return;

        try
        {
            var pids = new HashSet<int>();
            foreach (var procName in targetProcesses)
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    try { pids.Add(p.Id); }
                    finally { p.Dispose(); }
                }
            }

            if (pids.Count == 0)
                return;

            foreach (var hwnd in FindVisibleTopLevelWindowsForPids(pids))
            {
                ShowWindowAsync(hwnd, SW_SHOWMINNOACTIVE);
            }
        }
        catch
        {
            // Ignore window enumeration errors
        }
    }

    public void FocusSteamBigPicture()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;

        try
        {
            var pids = new HashSet<int>();
            foreach (var procName in new[] { "steamwebhelper", "steam" })
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    try { pids.Add(p.Id); }
                    finally { p.Dispose(); }
                }
            }

            if (pids.Count == 0)
                return;

            var hwnd = FindSteamBigPictureWindow(pids);
            if (hwnd != IntPtr.Zero)
            {
                BringWindowToForeground(hwnd);
                _logger.LogDebug("Restored foreground focus to Steam Big Picture.");
            }
        }
        catch
        {
            // Ignore Steam focus errors
        }
    }

    private const int SW_SHOWMINNOACTIVE = 7;
    private const int SW_RESTORE = 9;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int capacity);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern long GetWindowLongPtr(IntPtr hWnd, int nIndex);

    private static List<IntPtr> FindVisibleTopLevelWindowsForPids(HashSet<int> pids)
    {
        var results = new List<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pids.Contains((int)pid))
            {
                results.Add(hwnd);
            }
            return true;
        }, IntPtr.Zero);
        return results;
    }

    private static IntPtr FindBestTopLevelWindowForPids(HashSet<int> pids)
    {
        IntPtr fallback = IntPtr.Zero;
        IntPtr best = IntPtr.Zero;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (!pids.Contains((int)pid))
                return true;

            long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
            if ((exStyle & WS_EX_TOOLWINDOW) != 0)
                return true;

            if (fallback == IntPtr.Zero)
                fallback = hwnd;

            if (GetWindowTextLength(hwnd) > 0)
            {
                best = hwnd;
                return false;
            }

            return true;
        }, IntPtr.Zero);

        return best != IntPtr.Zero ? best : fallback;
    }

    private static IntPtr FindSteamBigPictureWindow(HashSet<int> pids)
    {
        IntPtr best = IntPtr.Zero;
        IntPtr fallback = IntPtr.Zero;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (!pids.Contains((int)pid))
                return true;

            int len = GetWindowTextLength(hwnd);
            if (len <= 0)
                return true;

            var sb = new System.Text.StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            string title = sb.ToString();

            if (title.Contains("Big Picture", StringComparison.OrdinalIgnoreCase))
            {
                best = hwnd;
                return false;
            }

            if (title.Equals("Steam", StringComparison.OrdinalIgnoreCase))
            {
                fallback = hwnd;
            }

            return true;
        }, IntPtr.Zero);

        return best != IntPtr.Zero ? best : fallback;
    }

    private static void BringWindowToForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;

        IntPtr fg = GetForegroundWindow();
        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SW_RESTORE);
        }
        if (GetForegroundWindow() == hwnd)
            return;

        uint currentThread = GetCurrentThreadId();
        uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        uint targetThread = GetWindowThreadProcessId(hwnd, out _);

        bool attachedFg = false;
        bool attachedTarget = false;
        try
        {
            if (fgThread != 0 && fgThread != currentThread)
                attachedFg = AttachThreadInput(currentThread, fgThread, true);
            if (targetThread != 0 && targetThread != currentThread)
                attachedTarget = AttachThreadInput(currentThread, targetThread, true);

            SetForegroundWindow(hwnd);
            BringWindowToTop(hwnd);
        }
        finally
        {
            if (attachedTarget)
                AttachThreadInput(currentThread, targetThread, false);
            if (attachedFg)
                AttachThreadInput(currentThread, fgThread, false);
        }
    }

}

public class ProcessTracker
{
    private readonly IProcessProvider _provider;
    private readonly Logger _logger;

    public ProcessTracker(IProcessProvider provider, Logger logger)
    {
        _provider = provider;
        _logger = logger;
    }

    /// <summary>
    /// How long to wait for a launcher that went away by itself to come back, so it can be closed.
    /// A launcher holds a forced self-update while a game runs and installs it when the game ends:
    /// it exits, an installer runs, and the installer starts it again. Measured with the Epic
    /// Games Launcher: 2 s from its exit to its return, the installer taking 1.8 to 2.8 s.
    /// </summary>
    public TimeSpan LauncherRestartWatch { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>What a launcher that has just come back gets to finish its update before it is closed.</summary>
    public TimeSpan LauncherRestartSettle { get; set; } = TimeSpan.FromSeconds(2);

    private bool IsAnyRunning(string[] processNames)
    {
        return processNames.Any(name => _provider.GetRunningInstanceCount(name) > 0);
    }

    /// <summary>
    /// The launcher was running when the game ended and was gone, without having been closed, when
    /// its turn came: it is restarting itself to install an update, and whatever is installing it
    /// will start it again once this process is no longer there to close it. So wait for it.
    /// </summary>
    private async Task CloseRestartedLauncherAsync(string launchCommand, string[] launcherTargets, CancellationToken cancellationToken)
    {
        _logger.LogInfo($"The launcher exited by itself after the game, as it does to install an update. Waiting up to {LauncherRestartWatch.TotalSeconds:0.#}s for it to come back...");

        var step = TimeSpan.FromMilliseconds(250);
        var deadline = DateTime.UtcNow + LauncherRestartWatch;
        while (!IsAnyRunning(launcherTargets))
        {
            if (DateTime.UtcNow >= deadline)
            {
                _logger.LogInfo("The launcher did not come back.");
                return;
            }

            await Task.Delay(step, cancellationToken);
        }

        _logger.LogInfo("The launcher is back. Closing it...");

        // Keep its window out of the way while it finishes what it restarted for.
        var settled = DateTime.UtcNow + LauncherRestartSettle;
        do
        {
            _provider.MinimizeLauncherWindows(launchCommand);
            var remaining = settled - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;

            await Task.Delay(remaining < step ? remaining : step, cancellationToken);
        }
        while (true);

        _provider.CloseLauncherProcesses(launchCommand);
    }

    public async Task<int> RunAsync(Options options, CancellationToken cancellationToken = default)
    {
        // 1. Take initial process snapshot
        _logger.LogDebug("Capturing initial process snapshot...");
        var initialSnapshot = _provider.CaptureSnapshot();
        _logger.LogDebug($"Snapshot recorded with {initialSnapshot.Processes.Count} running processes.");

        // 2. Launch target command/URI
        if (!_provider.Launch(options.LaunchCommand))
        {
            return 1;
        }

        // 3. Track game session lifetime
        _logger.LogInfo($"Monitoring game session (timeout waiting for start: {options.TimeoutSeconds}s)...");
        bool gameStarted = await TrackGameSessionAsync(initialSnapshot, options, cancellationToken);

        if (!gameStarted)
        {
            _logger.LogError($"Target process failed to start within {options.TimeoutSeconds} seconds.");
            return 1;
        }

        // 4. Close ONLY the specific launcher associated with this game, and ONLY if --close-launcher was requested
        if (options.CloseLauncher)
        {
            var launcherTargets = DefaultProcessProvider.GetLauncherProcessNames(options.LaunchCommand);
            if (launcherTargets.Length > 0)
            {
                // Seen now and gone by the time it is closed means it left by itself: see below.
                bool launcherWasRunning = IsAnyRunning(launcherTargets);

                // Suppress any launcher window (e.g. EA App popping up on game exit) immediately
                // and return focus to Steam Big Picture while cloud saves sync.
                _provider.MinimizeLauncherWindows(options.LaunchCommand);
                _provider.FocusSteamBigPicture();

                if (options.SyncDelaySeconds > 0)
                {
                    _logger.LogInfo($"Waiting {options.SyncDelaySeconds}s for launcher cloud saves to sync before closing...");
                    var deadline = DateTime.UtcNow.AddSeconds(options.SyncDelaySeconds);
                    while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
                    {
                        var remaining = deadline - DateTime.UtcNow;
                        var step = remaining > TimeSpan.FromMilliseconds(500)
                            ? TimeSpan.FromMilliseconds(500)
                            : remaining;
                        if (step > TimeSpan.Zero)
                        {
                            await Task.Delay(step, cancellationToken);
                        }
                        _provider.MinimizeLauncherWindows(options.LaunchCommand);
                    }
                }

                bool launcherLeftByItself = launcherWasRunning && !IsAnyRunning(launcherTargets);

                _logger.LogInfo($"Closing launcher processes associated with '{options.LaunchCommand}'...");
                _provider.CloseLauncherProcesses(options.LaunchCommand);

                if (launcherLeftByItself)
                {
                    await CloseRestartedLauncherAsync(options.LaunchCommand, launcherTargets, cancellationToken);
                }

                _provider.FocusSteamBigPicture();
            }
            else
            {
                _logger.LogDebug("Direct executable launch: no third-party launcher needs to be closed.");
                _provider.FocusSteamBigPicture();
            }
        }
        else
        {
            _provider.FocusSteamBigPicture();
        }

        _logger.LogInfo("Game session ended. Non-Steam Launcher exiting with code 0.");
        return 0;
    }


    public static string? InferTargetProcessName(string? launchCommand)
    {
        if (string.IsNullOrWhiteSpace(launchCommand))
            return null;

        string clean = launchCommand.Trim('"', '\'');

        if (clean.Contains("://", StringComparison.Ordinal))
            return null;

        if (!clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return null;

        string name = Path.GetFileNameWithoutExtension(clean);
        if (string.IsNullOrWhiteSpace(name))
            return null;

        if (LauncherFilter.IsLauncherOrSystemProcess(name))
            return null;

        if (name.Contains("launcher", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("bootstrap", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("setup", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return name;
    }

    public static bool IsLikelyBootstrapper(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return false;

        return processName.Contains("launcher", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("bootstrap", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("prelauncher", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("updater", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("patcher", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("splash", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("setup", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> TrackGameSessionAsync(ProcessSnapshot initialSnapshot, Options options, CancellationToken cancellationToken)
    {
        var startTime = DateTime.UtcNow;
        var timeoutSpan = TimeSpan.FromSeconds(options.TimeoutSeconds);

        string? effectiveProcessName = !string.IsNullOrEmpty(options.ProcessName)
            ? options.ProcessName
            : InferTargetProcessName(options.LaunchCommand);

        if (string.IsNullOrEmpty(effectiveProcessName))
        {
            string? resolvedExe = Sync.EpicGamesScanner.ResolveLaunchExecutableForUri(options.LaunchCommand);
            if (!string.IsNullOrEmpty(resolvedExe))
            {
                effectiveProcessName = InferTargetProcessName(resolvedExe);
            }
        }

        if (string.IsNullOrEmpty(options.ProcessName) && !string.IsNullOrEmpty(effectiveProcessName))
        {
            _logger.LogInfo($"Inferred target game process from executable: '{effectiveProcessName}'");
        }

        var trackedGamePids = new HashSet<int>();
        string? primaryProcessName = effectiveProcessName;
        bool hasGameStarted = false;
        DateTime? firstGameDetectedAt = null;
        bool hasWaitedForLauncherHandoff = false;
        bool hasFocusedGameWindow = false;
        DateTime? gameWindowWatchStartedAt = null;
        var launcherProcessNames = DefaultProcessProvider.GetLauncherProcessNames(options.LaunchCommand);
        bool isDirectExeWithStoreLauncher = !string.IsNullOrWhiteSpace(options.LaunchCommand)
            && !options.LaunchCommand.Contains("://", StringComparison.Ordinal)
            && launcherProcessNames.Length > 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            if (options.DisableOverlay)
            {
                _provider.KillOverlayProcesses();
            }

            var currentSnapshot = _provider.CaptureSnapshot();
            var newProcesses = initialSnapshot.GetNewProcesses(currentSnapshot);

            var gameCandidates = newProcesses
                .Where(p => !LauncherFilter.IsLauncherOrSystemProcess(p.ProcessName))
                .ToList();

            if (!string.IsNullOrEmpty(effectiveProcessName))
            {
                gameCandidates = gameCandidates
                    .Where(p => p.ProcessName.Equals(effectiveProcessName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            else if (hasGameStarted && !string.IsNullOrEmpty(primaryProcessName))
            {
                if (!IsLikelyBootstrapper(primaryProcessName))
                {
                    // Lock onto the detected game process name so unrelated background apps
                    // (e.g., compilers, IDEs, telemetry, taskkill) started during the session
                    // are never mistakenly tracked as game processes.
                    gameCandidates = gameCandidates
                        .Where(p => p.ProcessName.Equals(primaryProcessName, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }
                else
                {
                    // Primary process is a bootstrapper (e.g., *Launcher.exe). If a non-bootstrapper
                    // game process appears, promote it to primary and lock onto it.
                    var promotedGame = gameCandidates.FirstOrDefault(p => !IsLikelyBootstrapper(p.ProcessName));
                    if (promotedGame != null)
                    {
                        _logger.LogInfo($"Promoted target game process from bootstrapper '{primaryProcessName}' to '{promotedGame.ProcessName}' (PID: {promotedGame.Id})");
                        primaryProcessName = promotedGame.ProcessName;
                        trackedGamePids.Clear();
                        gameCandidates = gameCandidates
                            .Where(p => p.ProcessName.Equals(primaryProcessName, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                    }
                    else
                    {
                        gameCandidates = gameCandidates
                            .Where(p => p.ProcessName.Equals(primaryProcessName, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                    }
                }
            }

            foreach (var p in gameCandidates)
            {
                if (trackedGamePids.Add(p.Id))
                {
                    _logger.LogInfo($"Detected active game process: '{p.ProcessName}' (PID: {p.Id})");
                    primaryProcessName ??= p.ProcessName;
                }
            }

            // Waiting for initial game process to start
            if (!hasGameStarted)
            {
                if (trackedGamePids.Count > 0)
                {
                    hasGameStarted = true;
                    firstGameDetectedAt ??= DateTime.UtcNow;
                }
                else if (!string.IsNullOrEmpty(effectiveProcessName) && _provider.GetRunningInstanceCount(effectiveProcessName) > 0)
                {
                    _logger.LogInfo($"Detected running instance of explicit process: '{effectiveProcessName}'");
                    hasGameStarted = true;
                    firstGameDetectedAt ??= DateTime.UtcNow;
                }
                else
                {
                    if (DateTime.UtcNow - startTime > timeoutSpan)
                    {
                        if (hasWaitedForLauncherHandoff)
                        {
                            _logger.LogWarning($"Game process '{primaryProcessName}' did not relaunch within {options.TimeoutSeconds}s after launcher handoff. Ending session.");
                            return true;
                        }
                        return false;
                    }

                    _logger.LogDebug("Waiting for game process to start...");
                    await Task.Delay(500, cancellationToken);
                    continue;
                }
            }

            // Count how many tracked game processes are currently active
            int activeCount = 0;
            foreach (var pid in trackedGamePids)
            {
                if (currentSnapshot.Processes.ContainsKey(pid))
                {
                    activeCount++;
                }
            }

            if (!string.IsNullOrEmpty(primaryProcessName))
            {
                int nameCount = _provider.GetRunningInstanceCount(primaryProcessName);
                if (nameCount > activeCount)
                {
                    activeCount = nameCount;
                }
            }

            if (activeCount == 0)
            {
                // Brief pause and re-check to ensure no sub-process transitions
                await Task.Delay(1500, cancellationToken);
                var recheckSnapshot = _provider.CaptureSnapshot();
                var recheckNew = initialSnapshot.GetNewProcesses(recheckSnapshot);
                var recheckGame = recheckNew
                    .Where(p => !LauncherFilter.IsLauncherOrSystemProcess(p.ProcessName))
                    .ToList();

                if (!string.IsNullOrEmpty(effectiveProcessName))
                {
                    recheckGame = recheckGame
                        .Where(p => p.ProcessName.Equals(effectiveProcessName, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                int recheckActiveCount = 0;
                foreach (var p in recheckGame)
                {
                    if (trackedGamePids.Contains(p.Id) || (primaryProcessName != null && p.ProcessName.Equals(primaryProcessName, StringComparison.OrdinalIgnoreCase)))
                    {
                        recheckActiveCount++;
                    }
                }

                if (!string.IsNullOrEmpty(primaryProcessName))
                {
                    int nameCount = _provider.GetRunningInstanceCount(primaryProcessName);
                    if (nameCount > recheckActiveCount)
                    {
                        recheckActiveCount = nameCount;
                    }
                }

                if (recheckActiveCount == 0)
                {
                    // Direct-exe store games (e.g. EA App / EA Play titles like UnravelTwo.exe)
                    // often exit their initial stub process within a few seconds after spawning
                    // EADesktop.exe, which then validates the license and relaunches the real game.
                    if (isDirectExeWithStoreLauncher &&
                        !hasWaitedForLauncherHandoff &&
                        firstGameDetectedAt.HasValue &&
                        (DateTime.UtcNow - firstGameDetectedAt.Value) < TimeSpan.FromSeconds(20) &&
                        IsInteractiveStoreLauncherRunning(recheckSnapshot, launcherProcessNames))
                    {
                        _logger.LogInfo($"Initial game process '{primaryProcessName}' exited quickly while store launcher is active; waiting for launcher handoff/relaunch (up to {options.TimeoutSeconds}s)...");
                        hasWaitedForLauncherHandoff = true;
                        hasGameStarted = false;
                        hasFocusedGameWindow = false;
                        gameWindowWatchStartedAt = null;
                        trackedGamePids.Clear();
                        startTime = DateTime.UtcNow;
                        continue;
                    }

                    _logger.LogInfo("All game processes have exited.");
                    return true;
                }
            }
            else if (!hasFocusedGameWindow &&
                     !string.IsNullOrEmpty(primaryProcessName) &&
                     !IsLikelyBootstrapper(primaryProcessName))
            {
                gameWindowWatchStartedAt ??= DateTime.UtcNow;
                if (DateTime.UtcNow - gameWindowWatchStartedAt.Value <= TimeSpan.FromSeconds(90))
                {
                    if (_provider.FocusGameWindow(primaryProcessName))
                    {
                        hasFocusedGameWindow = true;
                        if (launcherProcessNames.Length > 0)
                        {
                            _provider.MinimizeLauncherWindows(options.LaunchCommand);
                        }
                    }
                }
                else
                {
                    hasFocusedGameWindow = true;
                }
            }

            _logger.LogDebug($"Monitoring game session: {activeCount} active process(es)");
            await Task.Delay(1000, cancellationToken);
        }

        return trackedGamePids.Count > 0;
    }

    private static readonly HashSet<string> BackgroundOnlyLauncherServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "EABackgroundService",
        "OriginClientService",
        "OriginWebHelperService",
        "GalaxyClientService",
        "GalaxyCommunication",
        "UplayService",
        "GamingServices",
        "gamingservicesnet"
    };

    private static bool IsInteractiveStoreLauncherRunning(ProcessSnapshot snapshot, string[] launcherProcessNames)
    {
        foreach (var procName in launcherProcessNames)
        {
            if (BackgroundOnlyLauncherServices.Contains(procName))
                continue;

            if (snapshot.Processes.Values.Any(name => name.Equals(procName, StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        return false;
    }

    private static bool CheckIfLauncherWasRunningInitially(ProcessSnapshot initialSnapshot, string launchCommand)
    {
        var targetProcesses = DefaultProcessProvider.GetLauncherProcessNames(launchCommand);
        foreach (var procName in targetProcesses)
        {
            if (initialSnapshot.Processes.Values.Any(name => name.Equals(procName, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }
}


