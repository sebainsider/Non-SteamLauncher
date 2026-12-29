using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NonSteamLauncher;

public interface IProcessProvider
{
    ProcessSnapshot CaptureSnapshot();
    bool Launch(string commandOrUri);
    int? SessionId => null;
    ProcessIdentity? LaunchedProcess => null;
    ProcessIdentity? Identify(int pid) => null;
    bool InCurrentSession(int pid) => true;
    void ApplyToProcess(ProcessIdentity process, LaunchProcessAction action) { }
    bool FocusGameWindow(ProcessInfo game) => FocusGameWindow(game.ProcessName);

    // Compatibility for external providers. Tracking never dispatches name-only actions.
    int GetRunningInstanceCount(string processName) => 0;
    void CloseLauncherProcesses(string launchCommand) { }
    void KillOverlayProcesses() { }
    bool FocusGameWindow(string processName) => false;
    void MinimizeLauncherWindows(string launchCommand) { }
    void FocusSteamBigPicture() { }
}

public class DefaultProcessProvider : IProcessProvider
{
    private readonly Logger _logger;

    public int? SessionId { get; }
    public ProcessIdentity? LaunchedProcess { get; private set; }
    public ProcessIdentity? Identify(int pid) => NativeProcess.Inspect(pid);
    public bool InCurrentSession(int pid) => !OperatingSystem.IsWindows() ||
        (NativeProcess.ProcessIdToSessionId(pid, out var session) && session == SessionId);

    public DefaultProcessProvider(Logger logger)
    {
        _logger = logger;
        if (OperatingSystem.IsWindows() && NativeProcess.ProcessIdToSessionId(Environment.ProcessId, out var session))
            SessionId = session;
    }

    private ProcessSnapshot? _latest;
    public ProcessSnapshot CaptureSnapshot() => _latest = ProcessSnapshot.Capture();

    public bool Launch(string commandOrUri)
    {
        try
        {
            string cleanCommand = commandOrUri.Trim('"', '\'');

            LaunchedProcess = null;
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
            // A protocol handler can reuse an existing client and return no process.
            // A failed identity lookup must never launch the command a second time.
            if (proc != null)
            {
                try { if (!proc.HasExited) LaunchedProcess = Identify(proc.Id); }
                catch (Exception ex) { _logger.LogDebug($"Could not verify launcher identity: {ex.Message}"); }
            }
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

    public void ApplyToProcess(ProcessIdentity process, LaunchProcessAction action)
    {
        if (process.SessionId != SessionId) return;
        try
        {
            if (!NativeProcess.Apply(process, action, pid =>
                {
                    foreach (var hwnd in FindVisibleTopLevelWindowsForPids([pid]))
                    {
                        GetWindowThreadProcessId(hwnd, out var owner);
                        if (owner == pid) ShowWindowAsync(hwnd, SW_SHOWMINNOACTIVE);
                    }
                }))
                _logger.LogDebug($"Skipped {action} for {process.Name} (PID {process.Id}): process changed or inaccessible.");
        }
        catch (Exception ex)
        {
            _logger.LogDebug($"Skipped {action} for {process.Name} (PID {process.Id}): {ex.Message}");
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

    public bool FocusGameWindow(ProcessInfo game)
    {
        if (!OperatingSystem.IsWindows() || !InCurrentSession(game.Id)) return false;
        try
        {
            var hwnd = FindBestTopLevelWindowForPids([game.Id]);
            if (hwnd == IntPtr.Zero) return false;
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner != game.Id) return false;
            BringWindowToForeground(hwnd);
            _logger.LogInfo($"Brought game window '{game.ProcessName}' to foreground.");
            return true;
        }
        catch { return false; }
    }

    public void FocusSteamBigPicture()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;

        try
        {
            var pids = (_latest ?? CaptureSnapshot()).Entries.Values
                .Where(p => p.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase) ||
                    p.ProcessName.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase))
                .Where(p => InCurrentSession(p.Id))
                .Select(p => p.Id).ToHashSet();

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
        if (fg == hwnd)
            return;

        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SW_RESTORE);
        }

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

    private async Task CloseRestartedLauncherAsync(LaunchProcesses session, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        while (!session.HasLauncher)
        {
            if (watch.Elapsed >= LauncherRestartWatch) return;
            await Task.Delay(250, ct);
            session.Observe(_provider.CaptureSnapshot());
        }

        // The updater may have started a new client. Leave the updater itself untouched.
        watch.Restart();
        while (watch.Elapsed < LauncherRestartSettle && session.HasLauncher)
        {
            session.Minimize();
            await Task.Delay(250, ct);
            session.Observe(_provider.CaptureSnapshot());
        }
        ct.ThrowIfCancellationRequested();
        session.Close();
    }

    public async Task<int> RunAsync(Options options, CancellationToken cancellationToken = default)
    {
        // 1. Take initial process snapshot
        _logger.LogDebug("Capturing initial process snapshot...");
        var initialSnapshot = _provider.CaptureSnapshot();
        _logger.LogDebug($"Snapshot recorded with {initialSnapshot.Entries.Count} running processes.");

        // 2. Launch target command/URI
        if (!_provider.Launch(options.LaunchCommand))
        {
            return 1;
        }

        // 3. Track game session lifetime
        _logger.LogInfo($"Monitoring game session (timeout waiting for start: {options.TimeoutSeconds}s)...");
        var session = new LaunchProcesses(_provider, initialSnapshot, options);
        bool gameStarted = await TrackGameSessionAsync(session, options, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (!gameStarted)
        {
            _logger.LogError($"Target process failed to start within {options.TimeoutSeconds} seconds.");
            return 1;
        }

        // Minimize only clients verified during the game. User-owned clients stay untouched.
        if (options.CloseLauncher && session.HasLauncher)
        {
            session.Minimize();
            _provider.FocusSteamBigPicture();
            var delay = TimeSpan.FromSeconds(options.SyncDelaySeconds);
            var sync = Stopwatch.StartNew();
            do
            {
                var remaining = delay - sync.Elapsed;
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining > TimeSpan.FromMilliseconds(500) ? TimeSpan.FromMilliseconds(500) : remaining,
                        cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                session.Observe(_provider.CaptureSnapshot());
                if (sync.Elapsed >= delay) break;
                session.Minimize();
            }
            while (true);

            if (session.HasLauncher) session.Close();
            else await CloseRestartedLauncherAsync(session, cancellationToken);
        }

        _provider.FocusSteamBigPicture();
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

    public Task<bool> TrackGameSessionAsync(ProcessSnapshot initialSnapshot, Options options, CancellationToken cancellationToken) =>
        TrackGameSessionAsync(new LaunchProcesses(_provider, initialSnapshot, options), options, cancellationToken);

    private async Task<bool> TrackGameSessionAsync(LaunchProcesses session, Options options, CancellationToken cancellationToken)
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
        var launcherProcessNames = session.Store;
        bool isDirectExeWithStoreLauncher = !string.IsNullOrWhiteSpace(options.LaunchCommand)
            && !options.LaunchCommand.Contains("://", StringComparison.Ordinal)
            && launcherProcessNames.Count > 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            // Once the game is known, skip unrelated processes before calling any native API.
            bool promote = effectiveProcessName == null && hasGameStarted && IsLikelyBootstrapper(primaryProcessName);
            var expectedName = promote ? null : primaryProcessName;
            var gameCandidates = session.Observe(_provider.CaptureSnapshot())
                .Where(p => expectedName == null || p.ProcessName.Equals(expectedName, StringComparison.OrdinalIgnoreCase))
                .Where(p => !LauncherFilter.IsLauncherOrSystemProcess(p.ProcessName))
                .Where(p => _provider.InCurrentSession(p.Id))
                .ToList();

            if (promote)
            {
                var promotedGame = gameCandidates.FirstOrDefault(p => !IsLikelyBootstrapper(p.ProcessName));
                if (promotedGame != null)
                {
                    _logger.LogInfo($"Promoted target game process from bootstrapper '{primaryProcessName}' to '{promotedGame.ProcessName}' (PID: {promotedGame.Id})");
                    primaryProcessName = promotedGame.ProcessName;
                    trackedGamePids.Clear();
                }
                gameCandidates.RemoveAll(p => !p.ProcessName.Equals(primaryProcessName, StringComparison.OrdinalIgnoreCase));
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

            // Reuse this tick's snapshot even when the overlay switch is enabled.
            // A pre-existing instance with the same name must not extend the session.
            var activeCount = gameCandidates.Count;

            if (activeCount == 0)
            {
                // Brief pause and re-check to ensure no sub-process transitions
                await Task.Delay(1500, cancellationToken);
                var recheckSnapshot = _provider.CaptureSnapshot();
                var recheckActiveCount = session.Observe(recheckSnapshot).Count(p =>
                    p.ProcessName.Equals(primaryProcessName, StringComparison.OrdinalIgnoreCase) &&
                    _provider.InCurrentSession(p.Id));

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
                if (DateTime.UtcNow - gameWindowWatchStartedAt.Value <= TimeSpan.FromSeconds(15))
                {
                    var game = gameCandidates.FirstOrDefault(p => p.ProcessName.Equals(primaryProcessName, StringComparison.OrdinalIgnoreCase));
                    if (game != null && _provider.FocusGameWindow(game))
                    {
                        hasFocusedGameWindow = true;
                        if (launcherProcessNames.Count > 0)
                        {
                            session.Minimize();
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

    private bool IsInteractiveStoreLauncherRunning(ProcessSnapshot snapshot, IReadOnlySet<string> launcherProcessNames) =>
        snapshot.Entries.Values.Any(p => LaunchProcesses.IsClient(p.ProcessName) &&
            launcherProcessNames.Contains(p.ProcessName) && _provider.InCurrentSession(p.Id));
}
