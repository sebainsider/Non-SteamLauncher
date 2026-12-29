using NonSteamLauncher;
using Xunit;

namespace NonSteamLauncher.Tests;

public class MockProcessProvider : IProcessProvider
{
    public List<ProcessSnapshot> SnapshotsToReturn { get; set; } = new();
    public Dictionary<string, int> InstanceCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool LaunchResult { get; set; } = true;
    public string? LastLaunchedCommand { get; private set; }
    public bool CloseLauncherCalled { get; set; }
    public int CloseLauncherCallCount { get; private set; }
    /// <summary>Runs on each call to close the launcher, with the number of the call.</summary>
    public Action<int>? OnCloseLauncher { get; set; }
    /// <summary>Runs on each call to minimize the launcher's windows.</summary>
    public Action? OnMinimizeLauncherWindows { get; set; }
    public string? CloseLauncherCommandPassed { get; set; }
    public bool KillOverlayCalled { get; set; }
    public List<string> FocusedGameProcesses { get; } = new();
    public bool MinimizeLauncherWindowsCalled { get; set; }
    public bool FocusSteamBigPictureCalled { get; set; }

    private int _snapshotIndex;
    public int? SessionId => 1;
    public ProcessIdentity? LaunchedProcess { get; set; }
    public Dictionary<int, ProcessIdentity> Identities { get; } = [];
    public ProcessIdentity? Identify(int pid) => Identities.GetValueOrDefault(pid);
    public bool InCurrentSession(int pid) => Identify(pid) is not { } process || process.SessionId == SessionId;
    public List<(ProcessIdentity Process, LaunchProcessAction Action)> Actions { get; } = [];
    public int SnapshotCount { get; private set; }
    public int CountCalls { get; private set; }

    public ProcessSnapshot CaptureSnapshot()
    {
        SnapshotCount++;
        if (SnapshotsToReturn.Count > 0)
        {
            var snapshot = SnapshotsToReturn[Math.Min(_snapshotIndex++, SnapshotsToReturn.Count - 1)];
            return new ProcessSnapshot(snapshot.Entries.Values
                .Where(p => !InstanceCounts.TryGetValue(p.ProcessName, out var count) || count > 0));
        }

        if (LastLaunchedCommand == null) return new([]);
        int pid = 100;
        var procs = new List<ProcessInfo>();
        foreach (var (name, count) in InstanceCounts)
        {
            for (int i = 0; i < count; i++)
            {
                int id = name switch
                {
                    "EpicGamesLauncher" => Restarted ? 22 : 20,
                    "EpicGamesLauncherUpdate" => 21,
                    "EOSOverlayRenderer" => 23,
                    _ => pid++
                };
                procs.Add(new ProcessInfo(id, name, id == 22 ? 21 : 20));
                Identities.TryAdd(id, new(id, 1, id, $@"C:\Store\{name}.exe"));
            }
        }
        return new ProcessSnapshot(procs);
    }

    public bool Restarted { get; set; }
    public bool Launch(string commandOrUri)
    {
        LastLaunchedCommand = commandOrUri;
        if (InstanceCounts.ContainsKey("EpicGamesLauncher"))
            LaunchedProcess = new(20, 1, 20, @"C:\Store\EpicGamesLauncher.exe");
        return LaunchResult;
    }

    public void ApplyToProcess(ProcessIdentity process, LaunchProcessAction action)
    {
        Actions.Add((process, action));
        switch (action)
        {
            case LaunchProcessAction.Minimize: MinimizeLauncherWindows(LastLaunchedCommand!); break;
            case LaunchProcessAction.CloseLauncher: CloseLauncherProcesses(LastLaunchedCommand!); break;
            case LaunchProcessAction.DisableOverlay: KillOverlayProcesses(); break;
        }
    }

    public int GetRunningInstanceCount(string processName)
    {
        CountCalls++;
        if (InstanceCounts.TryGetValue(processName, out var count))
        {
            return count;
        }
        return 0;
    }

    public void CloseLauncherProcesses(string launchCommand)
    {
        CloseLauncherCalled = true;
        CloseLauncherCommandPassed = launchCommand;
        CloseLauncherCallCount++;
        OnCloseLauncher?.Invoke(CloseLauncherCallCount);
    }

    public void KillOverlayProcesses()
    {
        KillOverlayCalled = true;
    }

    public bool FocusGameWindow(string processName)
    {
        FocusedGameProcesses.Add(processName);
        return true;
    }

    public void MinimizeLauncherWindows(string launchCommand)
    {
        MinimizeLauncherWindowsCalled = true;
        OnMinimizeLauncherWindows?.Invoke();
    }

    public void FocusSteamBigPicture()
    {
        FocusSteamBigPictureCalled = true;
    }
}


public class ProcessTrackerTests
{
    private readonly Logger _logger = new Logger(verbose: false);

    [Fact]
    public async Task RunAsync_AutoDetectsNewGameProcess_AndMonitorsUntilExit()
    {
        var provider = new MockProcessProvider();

        // Initial snapshot before launch
        var initialProcs = new List<ProcessInfo>
        {
            new(10, "system"),
            new(20, "EpicGamesLauncher")
        };

        // Snapshot after launch: Epic helper and new game process start
        var afterLaunchProcs = new List<ProcessInfo>
        {
            new(10, "system"),
            new(20, "EpicGamesLauncher"),
            new(21, "EpicWebHelper"),
            new(100, "AlanWake2")
        };

        provider.SnapshotsToReturn = new List<ProcessSnapshot>
        {
            new(initialProcs),
            new(afterLaunchProcs)
        };

        // Initially AlanWake2 is running (1 instance), then exits (0 instances)
        provider.InstanceCounts["AlanWake2"] = 1;

        var tracker = new ProcessTracker(provider, _logger);
        var options = new Options
        {
            LaunchCommand = "com.epicgames.launcher://apps/Item?action=launch",
            SyncDelaySeconds = 0,
            TimeoutSeconds = 5
        };

        // Simulate process exiting after 600ms
        var trackerTask = tracker.RunAsync(options);
        await Task.Delay(600);
        provider.InstanceCounts["AlanWake2"] = 0;

        int exitCode = await trackerTask;

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsync_TimesOut_WhenNoGameProcessStarts()
    {
        var provider = new MockProcessProvider();

        var initialProcs = new List<ProcessInfo>
        {
            new(10, "system")
        };

        provider.SnapshotsToReturn = new List<ProcessSnapshot>
        {
            new(initialProcs)
        };

        var tracker = new ProcessTracker(provider, _logger);
        var options = new Options
        {
            LaunchCommand = "com.epicgames.launcher://apps/Item?action=launch",
            SyncDelaySeconds = 0,
            TimeoutSeconds = 1
        };

        int exitCode = await tracker.RunAsync(options);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task RunAsync_ExplicitProcessMode_WaitsForProcessAndSucceeds()
    {
        var provider = new MockProcessProvider();
        provider.InstanceCounts["Cyberpunk2077"] = 1;

        var tracker = new ProcessTracker(provider, _logger);
        var options = new Options
        {
            LaunchCommand = "steam://run/1091500",
            ProcessName = "Cyberpunk2077",
            SyncDelaySeconds = 0,
            TimeoutSeconds = 5
        };

        var trackerTask = tracker.RunAsync(options);
        await Task.Delay(600);
        provider.InstanceCounts["Cyberpunk2077"] = 0;

        int exitCode = await trackerTask;

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsync_IgnoresEpicServicesAndDetectsGame()
    {
        var provider = new MockProcessProvider();

        var initialProcs = new List<ProcessInfo>
        {
            new(10, "system")
        };

        // Epic Launcher and EOS services start alongside game
        var afterLaunchProcs = new List<ProcessInfo>
        {
            new(10, "system"),
            new(20, "EpicGamesLauncher"),
            new(21, "EpicWebHelper"),
            new(22, "EpicOnlineServicesHost"),
            new(23, "EOSOverlayRenderer-Win64-Shipping"),
            new(24, "CrashReportClient-Win64-Shipping"),
            new(25, "EasyAntiCheat_EOS"),
            new(100, "AlanWake2")
        };

        provider.SnapshotsToReturn = new List<ProcessSnapshot>
        {
            new(initialProcs),
            new(afterLaunchProcs)
        };

        provider.InstanceCounts["AlanWake2"] = 1;
        provider.InstanceCounts["EpicOnlineServicesHost"] = 1;

        var tracker = new ProcessTracker(provider, _logger);
        var options = new Options
        {
            LaunchCommand = "com.epicgames.launcher://apps/Item?action=launch",
            SyncDelaySeconds = 0,
            TimeoutSeconds = 5
        };

        var trackerTask = tracker.RunAsync(options);
        await Task.Delay(600);
        // Game exits, but EpicOnlineServicesHost is still running!
        provider.InstanceCounts["AlanWake2"] = 0;

        int exitCode = await trackerTask;

        // Non-Steam Launcher must succeed when AlanWake2 exits, even if EpicOnlineServicesHost is still running
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsync_WithCloseLauncher_CallsCloseLauncherProcesses()
    {
        var provider = new MockProcessProvider();
        provider.InstanceCounts["AlanWake2"] = 1;

        provider.InstanceCounts["EpicGamesLauncher"] = 1;
        var tracker = new ProcessTracker(provider, _logger);
        var options = new Options
        {
            LaunchCommand = "com.epicgames.launcher://apps/Item?action=launch",
            ProcessName = "AlanWake2",
            CloseLauncher = true,
            SyncDelaySeconds = 0,
            TimeoutSeconds = 5
        };

        var trackerTask = tracker.RunAsync(options);
        await Task.Delay(600);
        provider.InstanceCounts["AlanWake2"] = 0;

        int exitCode = await trackerTask;

        Assert.Equal(0, exitCode);
        Assert.True(provider.CloseLauncherCalled);
        Assert.Equal("com.epicgames.launcher://apps/Item?action=launch", provider.CloseLauncherCommandPassed);
    }

    private const string EpicLaunch = "com.epicgames.launcher://apps/Item?action=launch";

    /// <summary>
    /// The launcher's windows are also minimized once while the game runs. After the game, the
    /// first time is right after the tracker has noted whether the launcher is running.
    /// </summary>
    private static bool GameHasEnded(MockProcessProvider provider) => provider.InstanceCounts["AlanWake2"] == 0;

    private async Task<int> RunEpicGameToItsEnd(MockProcessProvider provider, ProcessTracker tracker)
    {
        provider.InstanceCounts["AlanWake2"] = 1;
        var options = new Options
        {
            LaunchCommand = EpicLaunch,
            ProcessName = "AlanWake2",
            CloseLauncher = true,
            SyncDelaySeconds = 0,
            TimeoutSeconds = 5
        };

        var trackerTask = tracker.RunAsync(options);
        await Task.Delay(600);
        provider.InstanceCounts["AlanWake2"] = 0;
        return await trackerTask;
    }

    [Fact]
    public async Task RunAsync_LauncherRestartsItselfAfterTheGame_IsClosedOnceItIsBack()
    {
        // The Epic Games Launcher installing a forced update: running when the game ends, gone
        // when its turn to be closed comes, and started again by its installer a moment later.
        var provider = new MockProcessProvider();
        provider.InstanceCounts["EpicGamesLauncher"] = 1;
        provider.InstanceCounts["EpicGamesLauncherUpdate"] = 1;
        provider.OnMinimizeLauncherWindows = () =>
        {
            if (GameHasEnded(provider) && !provider.Restarted)
            {
                provider.InstanceCounts["EpicGamesLauncher"] = 0;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(400);
                    provider.Restarted = true;
                    provider.InstanceCounts["EpicGamesLauncher"] = 1;
                });
            }
        };
        provider.OnCloseLauncher = _ => provider.InstanceCounts["EpicGamesLauncher"] = 0;

        var tracker = new ProcessTracker(provider, _logger)
        {
            LauncherRestartWatch = TimeSpan.FromSeconds(5),
            LauncherRestartSettle = TimeSpan.FromMilliseconds(100)
        };

        int exitCode = await RunEpicGameToItsEnd(provider, tracker);

        Assert.Equal(0, exitCode);
        Assert.Equal(1, provider.CloseLauncherCallCount);
        Assert.Equal(22, Assert.Single(provider.Actions, a => a.Action == LaunchProcessAction.CloseLauncher).Process.Id);
        Assert.Equal(0, provider.InstanceCounts["EpicGamesLauncher"]);
    }

    [Fact]
    public async Task RunAsync_LauncherThatLeftAndDoesNotComeBack_StopsWaiting()
    {
        var provider = new MockProcessProvider();
        provider.InstanceCounts["EpicGamesLauncher"] = 1;
        provider.OnMinimizeLauncherWindows = () =>
        {
            if (GameHasEnded(provider))
                provider.InstanceCounts["EpicGamesLauncher"] = 0;
        };
        var waited = System.Diagnostics.Stopwatch.StartNew();

        var tracker = new ProcessTracker(provider, _logger)
        {
            LauncherRestartWatch = TimeSpan.FromMilliseconds(600),
            LauncherRestartSettle = TimeSpan.FromMilliseconds(100)
        };

        int exitCode = await RunEpicGameToItsEnd(provider, tracker);

        Assert.Equal(0, exitCode);
        Assert.Equal(0, provider.CloseLauncherCallCount);
        // The 600 ms the game ran, and then the 600 ms of waiting for the launcher.
        Assert.True(waited.ElapsedMilliseconds >= 1100, $"Ended after {waited.ElapsedMilliseconds} ms, without waiting for the launcher.");
    }

    [Fact]
    public async Task RunAsync_LauncherStillRunningWhenClosed_IsNotWaitedFor()
    {
        var provider = new MockProcessProvider();
        provider.InstanceCounts["EpicGamesLauncher"] = 1;
        provider.OnCloseLauncher = _ => provider.InstanceCounts["EpicGamesLauncher"] = 0;

        // Long enough to fail the test on time if the wait were to start.
        var tracker = new ProcessTracker(provider, _logger) { LauncherRestartWatch = TimeSpan.FromSeconds(30) };

        var run = RunEpicGameToItsEnd(provider, tracker);
        var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.Same(run, finished);
        Assert.Equal(0, await run);
        Assert.Equal(1, provider.CloseLauncherCallCount);
    }

    [Fact]
    public async Task RunAsync_LauncherNotRunningWhenTheGameEnds_IsNotWaitedFor()
    {
        var provider = new MockProcessProvider();
        var tracker = new ProcessTracker(provider, _logger) { LauncherRestartWatch = TimeSpan.FromSeconds(30) };

        var run = RunEpicGameToItsEnd(provider, tracker);
        var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.Same(run, finished);
        Assert.Equal(0, await run);
        Assert.Equal(0, provider.CloseLauncherCallCount);
    }

    [Fact]
    public async Task RunAsync_TracksMultiStageGameBootstrapper_WithoutEarlyExit()
    {
        var provider = new MockProcessProvider();

        var initialProcs = new List<ProcessInfo>
        {
            new(10, "system")
        };

        // Step 1: Launcher opens bootstrapper (PID 100)
        var step1Procs = new List<ProcessInfo>
        {
            new(10, "system"),
            new(20, "EpicGamesLauncher"),
            new(100, "AlanWake2Launcher")
        };

        // Step 2: Bootstrapper spawns real game (PID 101)
        var step2Procs = new List<ProcessInfo>
        {
            new(10, "system"),
            new(20, "EpicGamesLauncher"),
            new(100, "AlanWake2Launcher"),
            new(101, "AlanWake2-Win64-Shipping")
        };

        // Step 3: Bootstrapper (PID 100) exits, but real game (PID 101) remains
        var step3Procs = new List<ProcessInfo>
        {
            new(10, "system"),
            new(20, "EpicGamesLauncher"),
            new(101, "AlanWake2-Win64-Shipping")
        };

        provider.SnapshotsToReturn = new List<ProcessSnapshot>
        {
            new(initialProcs),
            new(step1Procs),
            new(step2Procs),
            new(step3Procs)
        };

        var tracker = new ProcessTracker(provider, _logger);
        var options = new Options
        {
            LaunchCommand = "com.epicgames.launcher://apps/Item?action=launch",
            SyncDelaySeconds = 0,
            TimeoutSeconds = 5
        };

        var trackerTask = tracker.RunAsync(options);
        await Task.Delay(1200);

        // After 1.2s, step 3 is reached. Real game (PID 101) is still alive.
        // Signal real game exit by setting empty snapshot
        provider.SnapshotsToReturn.Add(new ProcessSnapshot(new[] { new ProcessInfo(10, "system"), new ProcessInfo(20, "EpicGamesLauncher") }));

        int exitCode = await trackerTask;

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsync_WithDisableOverlay_CallsKillOverlayProcesses()
    {
        var provider = new MockProcessProvider();
        provider.InstanceCounts["AlanWake2"] = 1;

        provider.InstanceCounts["EpicGamesLauncher"] = 1;
        provider.InstanceCounts["EOSOverlayRenderer"] = 1;
        var tracker = new ProcessTracker(provider, _logger);
        var options = new Options
        {
            LaunchCommand = "com.epicgames.launcher://apps/Item?action=launch",
            ProcessName = "AlanWake2",
            DisableOverlay = true,
            SyncDelaySeconds = 0,
            TimeoutSeconds = 5
        };

        var trackerTask = tracker.RunAsync(options);
        await Task.Delay(600);
        provider.InstanceCounts["AlanWake2"] = 0;

        int exitCode = await trackerTask;

        Assert.Equal(0, exitCode);
        Assert.True(provider.KillOverlayCalled);
        Assert.Equal(0, provider.CountCalls);
        Assert.Equal(4, provider.SnapshotCount); // before, running, exited, transition recheck
    }

    [Fact]
    public async Task RunAsync_DirectExe_ExitsCleanlyEvenWhenBackgroundAppsSpawnAndStayRunning()
    {
        var provider = new MockProcessProvider();

        var initialProcs = new List<ProcessInfo>
        {
            new(10, "system"),
            new(20, "GalaxyClient")
        };

        var duringGameProcs = new List<ProcessInfo>
        {
            new(10, "system"),
            new(20, "GalaxyClient"),
            new(100, "witcher3"),
            new(200, "GameBar"),
            new(201, "XboxGameBarWidgets"),
            new(202, "RuntimeBroker"),
            new(203, "msedge"),
            new(204, "nvngx_update"),
            new(205, "FileCoAuth"),
            new(206, "git")
        };

        provider.SnapshotsToReturn = new List<ProcessSnapshot>
        {
            new(initialProcs),
            new(duringGameProcs)
        };

        provider.InstanceCounts["witcher3"] = 1;
        provider.InstanceCounts["GameBar"] = 1;
        provider.InstanceCounts["XboxGameBarWidgets"] = 1;
        provider.InstanceCounts["RuntimeBroker"] = 1;
        provider.InstanceCounts["msedge"] = 1;

        var tracker = new ProcessTracker(provider, _logger);
        var options = new Options
        {
            LaunchCommand = @"C:\Games\The Witcher 3 Wild Hunt GOTY\bin\x64_dx12\witcher3.exe",
            CloseLauncher = true,
            DisableOverlay = true,
            SyncDelaySeconds = 0,
            TimeoutSeconds = 5
        };

        var trackerTask = tracker.RunAsync(options);
        await Task.Delay(600);

        // Witcher 3 exits, while GameBar, RuntimeBroker, msedge remain running
        provider.InstanceCounts["witcher3"] = 0;

        int exitCode = await trackerTask;

        Assert.Equal(0, exitCode);
        // Direct DRM-free .exe must NOT close GOG Galaxy or any other open launchers
        Assert.False(provider.CloseLauncherCalled);
    }

    [Fact]
    public async Task RunAsync_WithoutCloseLauncherFlag_DoesNotCloseLauncher()
    {
        var provider = new MockProcessProvider();
        provider.InstanceCounts["AlanWake2"] = 1;

        var tracker = new ProcessTracker(provider, _logger);
        var options = new Options
        {
            LaunchCommand = "com.epicgames.launcher://apps/Item?action=launch",
            ProcessName = "AlanWake2",
            CloseLauncher = false,
            SyncDelaySeconds = 0,
            TimeoutSeconds = 5
        };

        var trackerTask = tracker.RunAsync(options);
        await Task.Delay(600);
        provider.InstanceCounts["AlanWake2"] = 0;

        int exitCode = await trackerTask;

        Assert.Equal(0, exitCode);
        Assert.False(provider.CloseLauncherCalled);
    }

    [Fact]
    public void GetLauncherProcessNames_MatchesOnlySpecificLauncher_AndEmptyForDirectExe()
    {
        var epicProcs = DefaultProcessProvider.GetLauncherProcessNames("com.epicgames.launcher://apps/Item?action=launch");
        Assert.Contains("EpicGamesLauncher", epicProcs);
        Assert.Contains("EpicGamesLauncherUpdate", epicProcs);
        Assert.Contains("EpicGamesLauncherMigrate", epicProcs);
        Assert.Contains("EpicGamesLauncherSetup", epicProcs);
        Assert.Contains("UnrealVersionSelector", epicProcs);
        Assert.DoesNotContain("EasyAntiCheat_EOS", epicProcs);
        Assert.DoesNotContain("GalaxyClient", epicProcs);
        Assert.DoesNotContain("EADesktop", epicProcs);

        var eaProcs = DefaultProcessProvider.GetLauncherProcessNames("origin2://game/launch?offerIds=123");
        Assert.Contains("EADesktop", eaProcs);
        Assert.DoesNotContain("EpicGamesLauncher", eaProcs);
        Assert.DoesNotContain("GalaxyClient", eaProcs);

        var gogUriProcs = DefaultProcessProvider.GetLauncherProcessNames("goggalaxy://openGameView/1495134320");
        Assert.Contains("GalaxyClient", gogUriProcs);
        Assert.DoesNotContain("EpicGamesLauncher", gogUriProcs);

        // Direct DRM-free executables should never close any launcher (including paths containing "ea" like Dead Space)
        Assert.Empty(DefaultProcessProvider.GetLauncherProcessNames(@"C:\Games\The Witcher 3 Wild Hunt GOTY\bin\x64_dx12\witcher3.exe"));
        Assert.Empty(DefaultProcessProvider.GetLauncherProcessNames(@"C:\Games\Dead Space\DeadSpace.exe"));

        // Smart LaunchOptions builder
        Assert.Contains("--close-launcher", NonSteamLauncher.Sync.Steam.SteamSyncService.BuildLaunchOptions("com.epicgames.launcher://apps/Item?action=launch"));
        Assert.DoesNotContain("--close-launcher", NonSteamLauncher.Sync.Steam.SteamSyncService.BuildLaunchOptions(@"C:\Games\The Witcher 3 Wild Hunt GOTY\bin\x64_dx12\witcher3.exe"));
    }

    [Fact]
    public async Task RunAsync_EpicUri_PropagatesFocusWithoutClosingAnExistingLauncher()
    {
        var provider = new MockProcessProvider();

        var initialProcs = new List<ProcessInfo>
        {
            new(10, "system"),
            new(20, "EpicGamesLauncher")
        };

        var gameStartedProcs = new List<ProcessInfo>
        {
            new(10, "system"),
            new(20, "EpicGamesLauncher"),
            new(21, "EpicGamesLauncherUpdate"),
            new(22, "msedgewebview2"),
            new(100, "AlanWake2")
        };

        // Unrelated background apps start while the game is running
        var duringGameWithUnrelatedProcs = new List<ProcessInfo>
        {
            new(10, "system"),
            new(20, "EpicGamesLauncher"),
            new(100, "AlanWake2"),
            new(200, "python"),
            new(201, "clang"),
            new(202, "OAWrapper"),
            new(203, "Antigravity"),
            new(204, "SpatialAudioLicenseSrv"),
            new(205, "taskkill")
        };

        provider.SnapshotsToReturn = new List<ProcessSnapshot>
        {
            new(initialProcs),
            new(gameStartedProcs),
            new(duringGameWithUnrelatedProcs)
        };

        provider.InstanceCounts["AlanWake2"] = 1;
        provider.InstanceCounts["python"] = 1;
        provider.InstanceCounts["Antigravity"] = 1;

        var tracker = new ProcessTracker(provider, _logger);
        var options = new Options
        {
            LaunchCommand = "com.epicgames.launcher://apps/UnmappedItem?action=launch&silent=true",
            CloseLauncher = true,
            DisableOverlay = true,
            SyncDelaySeconds = 0,
            TimeoutSeconds = 5
        };

        var trackerTask = tracker.RunAsync(options);
        await Task.Delay(1200);

        // AlanWake2 exits, while python and Antigravity remain running
        provider.InstanceCounts["AlanWake2"] = 0;

        int exitCode = await trackerTask;

        Assert.Equal(0, exitCode);
        Assert.False(provider.CloseLauncherCalled);
        Assert.False(provider.MinimizeLauncherWindowsCalled);
        Assert.True(provider.FocusSteamBigPictureCalled);
    }

    [Theory]
    [InlineData(@"C:\Games\The Witcher 3 Wild Hunt GOTY\bin\x64_dx12\witcher3.exe", "witcher3")]
    [InlineData(@"""C:\Games\Cyberpunk 2077\bin\x64\Cyberpunk2077.exe""", "Cyberpunk2077")]
    [InlineData("com.epicgames.launcher://apps/Item?action=launch", null)]
    [InlineData(@"C:\Games\The Witcher 3\REDprelauncher.exe", null)]
    [InlineData(@"C:\Games\SomeGame\GameLauncher.exe", null)]
    public void InferTargetProcessName_ReturnsExpectedProcessName(string command, string? expected)
    {
        Assert.Equal(expected, ProcessTracker.InferTargetProcessName(command));
    }

    [Fact]
    public void GetLauncherProcessNames_DetectsEAAppDirectExe_ViaInstallerManifest()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nsl-ea-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, "__Installer"));
            File.WriteAllText(Path.Combine(tempDir, "__Installer", "installerdata.xml"), "<DiPManifest />");
            string exePath = Path.Combine(tempDir, "UnravelTwo.exe");
            File.WriteAllBytes(exePath, Array.Empty<byte>());

            var launcherProcs = DefaultProcessProvider.GetLauncherProcessNames(exePath);

            Assert.Contains("EADesktop", launcherProcs);
            Assert.Contains("EACefSubProcess", launcherProcs);
            Assert.Contains("EALocalHostSvc", launcherProcs);

            string launchOpts = NonSteamLauncher.Sync.Steam.SteamSyncService.BuildLaunchOptions(exePath);
            Assert.Contains("--close-launcher", launchOpts);
            Assert.Contains("--disable-overlay", launchOpts);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RunAsync_EADirectExe_WaitsForLauncherHandoffAndClosesEADesktop()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nsl-ea-handoff-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, "__Installer"));
            File.WriteAllText(Path.Combine(tempDir, "__Installer", "installerdata.xml"), "<DiPManifest />");
            string exePath = Path.Combine(tempDir, "UnravelTwo.exe");
            File.WriteAllBytes(exePath, Array.Empty<byte>());

            var provider = new MockProcessProvider { LaunchedProcess = new(100, 1, 100, exePath) };
            provider.Identities[100] = provider.LaunchedProcess;
            provider.Identities[200] = new(200, 1, 200, @"C:\EA\EADesktop.exe");
            provider.Identities[201] = new(201, 1, 201, @"C:\EA\EACefSubProcess.exe");

            var initialProcs = new List<ProcessInfo>
            {
                new(10, "system")
            };

            // 1. Initial stub UnravelTwo.exe starts and spawns EADesktop
            var stubStartedProcs = new List<ProcessInfo>
            {
                new(10, "system"),
                new(100, "UnravelTwo"),
                new(200, "EADesktop", 100),
                new(201, "EACefSubProcess", 200)
            };

            // 2. Stub exits while EADesktop prepares the real game launch
            var handoffInProgressProcs = new List<ProcessInfo>
            {
                new(10, "system"),
                new(200, "EADesktop", 100),
                new(201, "EACefSubProcess", 200)
            };

            // 3. EADesktop relaunches the real UnravelTwo.exe (new PID 300)
            var realGameRunningProcs = new List<ProcessInfo>
            {
                new(10, "system"),
                new(200, "EADesktop", 100),
                new(201, "EACefSubProcess", 200),
                new(300, "UnravelTwo")
            };

            // 4. User closes the real game; EADesktop stays open until wrapper closes it
            var realGameExitedProcs = new List<ProcessInfo>
            {
                new(10, "system"),
                new(200, "EADesktop", 100),
                new(201, "EACefSubProcess", 200)
            };

            provider.SnapshotsToReturn = new List<ProcessSnapshot>
            {
                new(initialProcs),          // initial snapshot
                new(stubStartedProcs),      // detects stub PID 100
                new(handoffInProgressProcs),// stub exited -> activeCount == 0
                new(handoffInProgressProcs),// 1.5s recheck -> triggers handoff wait
                new(handoffInProgressProcs),// waiting for relaunch
                new(realGameRunningProcs),  // detects real game PID 300
                new(realGameExitedProcs),   // real game exited
                new(realGameExitedProcs)    // 1.5s recheck -> ends session
            };

            var tracker = new ProcessTracker(provider, _logger);
            var options = new Options
            {
                LaunchCommand = exePath,
                CloseLauncher = true,
                SyncDelaySeconds = 0,
                TimeoutSeconds = 10
            };

            int exitCode = await tracker.RunAsync(options);

            Assert.Equal(0, exitCode);
            Assert.True(provider.CloseLauncherCalled);
            Assert.Equal(exePath, provider.CloseLauncherCommandPassed);
            Assert.Contains("UnravelTwo", provider.FocusedGameProcesses);
            Assert.True(provider.MinimizeLauncherWindowsCalled);
            Assert.True(provider.FocusSteamBigPictureCalled);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}




