using Xunit;

namespace NonSteamLauncher.Tests;

public sealed class LaunchProcessSafetyTests
{
    private static readonly ProcessIdentity Root = new(21, 1, 500, @"C:\Store\EpicGamesLauncher.exe");

    private static MockProcessProvider Provider()
    {
        var provider = new MockProcessProvider { LaunchedProcess = Root };
        provider.Identities[21] = Root;
        return provider;
    }

    private static LaunchProcesses Session(MockProcessProvider provider, params ProcessInfo[] before) =>
        new(provider, new ProcessSnapshot(before), new Options
        {
            LaunchCommand = "com.epicgames.launcher://apps/test?action=launch",
            DisableOverlay = true, CloseLauncher = true
        });

    [Fact]
    public void OnlyVerifiedDescendantsOfTheLaunchedClientAreAffected()
    {
        var provider = Provider();
        var previous = new ProcessInfo(12, "EpicGamesLauncher");
        var tracker = Session(provider, previous);
        ProcessInfo[] processes =
        [
            previous, new(21, Root.Name), new(22, "EpicWebHelper", 21),
            new(23, "EpicGamesLauncherUpdate", 21), new(24, "EpicInstaller", 21),
            new(25, "EpicOnlineServicesHost", 21), new(26, "EpicOnlineServicesUser", 21),
            new(27, "EOSOverlayRenderer-Win64-Shipping", 21), new(28, "EOSOverlayRenderer", 12),
            new(29, "EOSOverlayRendererOther", 21), new(30, "EpicGamesLauncher", 99),
            new(31, "CrashReportClient", 21), new(32, "EpicWebHelper", 30)
        ];
        foreach (var proc in processes)
            provider.Identities.TryAdd(proc.Id, new(proc.Id, 1, 500 + proc.Id, $@"C:\Store\{proc.ProcessName}.exe"));

        tracker.Observe(new(processes));
        tracker.Minimize();
        tracker.Close();

        Assert.Equal(
            [(27, LaunchProcessAction.DisableOverlay), (21, LaunchProcessAction.Minimize),
                (21, LaunchProcessAction.CloseLauncher), (22, LaunchProcessAction.CloseLauncher)],
            provider.Actions.Select(a => (a.Process.Id, a.Action)).ToArray());
    }

    [Theory]
    [InlineData(0, 600L, @"C:\Store\EpicWebHelper.exe")]
    [InlineData(2, 600L, @"C:\Store\EpicWebHelper.exe")]
    [InlineData(1, 499L, @"C:\Store\EpicWebHelper.exe")]
    [InlineData(1, 600L, @"C:\Store\Other.exe")]
    [InlineData(1, 600L, @"EpicWebHelper.exe")]
    public void AParentPidDoesNotOverrideSessionTimeOrImageChecks(int session, long created, string path)
    {
        var provider = Provider();
        provider.Identities[22] = new(22, session, created, path);
        var tracker = Session(provider);
        tracker.Observe(new([new(21, Root.Name), new(22, "EpicWebHelper", 21)]));
        tracker.Close();
        Assert.Equal(Root, Assert.Single(provider.Actions).Process);
    }

    [Fact]
    public void ReusedOrPreexistingLauncherIdentityAndUnboundUrisNeverAuthorizeCleanup()
    {
        foreach (var state in new[] { "missing", "preexisting", "pid reused", "path changed", "other session" })
        {
            var provider = Provider();
            if (state == "missing") provider.LaunchedProcess = null;
            if (state == "pid reused") provider.Identities[21] = Root with { Created = 900 };
            if (state == "path changed") provider.Identities[21] = Root with { ImagePath = @"D:\Other\EpicGamesLauncher.exe" };
            if (state == "other session") provider.Identities[21] = Root with { SessionId = 2 };
            provider.Identities[22] = new(22, 1, 600, @"C:\Store\EOSOverlayRenderer.exe");
            var launcher = new ProcessInfo(21, Root.Name);
            var tracker = Session(provider, state == "preexisting" ? [launcher] : []);
            tracker.Observe(new([launcher, new(22, "EOSOverlayRenderer", 21)]));
            tracker.Minimize();
            tracker.Close();
            Assert.Empty(provider.Actions);
        }
    }

    [Fact]
    public void ManuallyRestartedClientDoesNotInheritThePreviousLaunchersAuthority()
    {
        var provider = Provider();
        var tracker = Session(provider);
        tracker.Observe(new([new(21, Root.Name)]));
        Assert.True(tracker.HasLauncher);
        tracker.Observe(new([]));
        provider.Identities[30] = Root with { Id = 30, Created = 800 };
        tracker.Observe(new([new(30, Root.Name, 42)]));
        tracker.Minimize();
        tracker.Close();
        Assert.Empty(provider.Actions);
    }

    [Fact]
    public void AForeignOverlayOrInaccessibleParentCannotBeKilledByName()
    {
        var provider = Provider();
        var tracker = Session(provider);
        provider.Identities[24] = new(24, 1, 700, @"C:\Store\EOSOverlayRenderer.exe");
        tracker.Observe(new([new(21, Root.Name), new(22, "Game", 21), new(24, "EOSOverlayRenderer", 22)]));
        Assert.Empty(provider.Actions);
        provider.Identities[22] = new(22, 1, 550, @"C:\Games\Game.exe");
        tracker.Observe(new([new(21, Root.Name), new(22, "Game", 21), new(24, "EOSOverlayRenderer", 22)]));
        var action = Assert.Single(provider.Actions);
        Assert.Equal(24, action.Process.Id);
        Assert.Equal(LaunchProcessAction.DisableOverlay, action.Action);
    }

    [Fact]
    public void ASecondOverlayCanStartAfterSeveralTicksWithoutAnOverlay()
    {
        var provider = Provider();
        var tracker = Session(provider);
        provider.Identities[22] = new(22, 1, 600, @"C:\Game\Game.exe");
        provider.Identities[23] = new(23, 1, 700, @"C:\Game\EOSOverlayRenderer.exe");
        provider.Identities[24] = new(24, 1, 800, @"C:\Game\EOSOverlayRenderer.exe");
        ProcessInfo[] running = [new(21, Root.Name), new(22, "Game", 21)];
        tracker.Observe(new([..running, new(23, "EOSOverlayRenderer", 22)]));
        tracker.Observe(new(running));
        tracker.Observe(new([..running, new(24, "EOSOverlayRenderer", 22)]));
        Assert.Equal([23, 24], provider.Actions.Select(a => a.Process.Id).ToArray());
    }

    [Fact]
    public void PidsReusedSinceTheSnapshotOrSinceThePreviousTickAreIgnored()
    {
        var provider = Provider();
        var tracker = Session(provider);
        provider.Identities[22] = new(22, 1, 600, @"C:\Store\EpicWebHelper.exe");
        ProcessInfo[] current = [new(21, Root.Name), new(22, "EpicWebHelper", 21)];
        tracker.Observe(new(current) { CapturedAt = 550 });
        tracker.Close();
        Assert.Equal(Root, Assert.Single(provider.Actions).Process);
        tracker.Observe(new(current) { CapturedAt = 650 });
        provider.Identities[22] = provider.Identities[22] with { Created = 700 };
        tracker.Observe(new(current) { CapturedAt = 750 });
        tracker.Close();
        Assert.Equal([21, 21], provider.Actions.Select(a => a.Process.Id).ToArray());
    }
}
