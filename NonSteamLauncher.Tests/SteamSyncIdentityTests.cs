using NonSteamLauncher.Sync;
using NonSteamLauncher.Sync.Steam;
using Xunit;

namespace NonSteamLauncher.Tests;

public sealed class SteamSyncIdentityTests : IDisposable
{
    private const string Epic = "com.epicgames.launcher://apps/Item?action=launch";
    private const string Ea = "origin2://game/launch?offerIds=Example";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("nsl-identity-");
    private string Vdf => Path.Combine(_root.FullName, "userdata", "42", "config", "shortcuts.vdf");
    private string Wrapper => Path.Combine(_root.FullName, "BigPicturePlus.exe");
    private Options Options => new() { SteamPath = _root.FullName, SkipArtwork = true, WrapperExePath = Wrapper };

    private sealed class Scanner(IReadOnlyList<InstalledGame> games) : IScanner
    {
        public string ScannerName => "Fake";
        public IReadOnlyList<InstalledGame> Scan() => games;
    }

    private SteamSyncService Service(IReadOnlyList<InstalledGame> games, Func<uint>? active = null) =>
        new(new GameDetector([new Scanner(games)]), new SteamLocator(activeProfile: active ?? (() => 42)), new Logger(false));

    private SteamShortcut Entry(uint id, string target, string store) => new()
    {
        AppId = id, AppName = "Example", Exe = Wrapper, LaunchOptions = SteamSyncService.BuildLaunchOptions(target),
        Tags = [store], LastPlayTime = 123
    };

    private static InstalledGame Game(string target, string store) =>
        new() { Title = "Example", LaunchUri = target, Launcher = store };

    private List<SteamShortcut> Saved() => ShortcutsVdfStore.ReadComplete(File.ReadAllBytes(Vdf));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExactProductWinsEvenWhenTheOtherStoreComesFirst(bool reverse)
    {
        var ea = Entry(12, Ea, "EA App");
        var epic = Entry(13, Epic, "Epic Games");
        epic.AppName = "Custom title";
        epic.LaunchOptions = $"--timeout 120 --launch \"{Epic}&silent=true\"";
        ShortcutsVdfStore.Save(Vdf, reverse ? [epic, ea] : [ea, epic], null);
        var original = File.ReadAllBytes(Vdf);

        var service = Service([Game(Epic, "Epic Games")]);
        var snapshot = service.Inspect(Options);
        Assert.Empty(snapshot.PendingGames);
        Assert.Equal(2, snapshot.ExistingGames.Count);
        Assert.Equal("Custom title", snapshot.ExistingGames.Single(g => g.AppId == 13).Title);
        Assert.True(service.Sync(Options).Success);
        Assert.Equal(original, File.ReadAllBytes(Vdf));
    }

    [Fact]
    public void EqualTitlesStaySeparateAndUseSteamIdsForTheActualNames()
    {
        ShortcutsVdfStore.Save(Vdf, [], null);
        var service = Service([Game(Epic, "Epic Games"), Game(Ea, "EA App")]);
        Assert.Equal(2, service.Inspect(Options).PendingGames.Count);
        Assert.True(service.Sync(Options).Success);
        var saved = Saved();
        Assert.Equal(2, saved.Count);
        Assert.Equal(2, saved.Select(s => s.AppId).Distinct().Count());
        Assert.Contains(saved, s => s.AppName == "Example");
        Assert.Contains(saved, s => s.AppName == $"Example ({s.Tags.Single()})");
        Assert.All(saved, s => Assert.Equal(SteamCrc32.GenerateAppId(s.Exe, s.AppName), s.AppId));
        var bytes = File.ReadAllBytes(Vdf);
        Assert.True(service.Sync(Options).Success);
        Assert.Equal(bytes, File.ReadAllBytes(Vdf));
    }

    [Fact]
    public void WrappingADirectShortcutPreservesItsComputedSteamIdentity()
    {
        var exe = Path.Combine(_root.FullName, "BigPicturePlus", "Game.exe");
        var shortcut = new SteamShortcut { AppName = "Example", Exe = exe };
        ShortcutsVdfStore.Save(Vdf, [shortcut], null);
        var game = Game(Ea, "EA App");
        game.ExecutablePath = exe;
        Assert.True(Service([game]).Sync(Options).Success);
        var wrapped = Assert.Single(Saved());
        Assert.Equal(SteamCrc32.GenerateAppId(exe, shortcut.AppName), wrapped.AppId);
        Assert.Equal(SteamSyncService.BuildLaunchOptions(Ea), wrapped.LaunchOptions);
    }

    [Fact]
    public void StaleAppIdCannotRetargetAGameInAnotherStore()
    {
        ShortcutsVdfStore.Save(Vdf, [Entry(12, Ea, "EA App")], null);
        var before = File.ReadAllBytes(Vdf);
        var game = Game(Epic, "Epic Games");
        game.AppId = 12;
        Assert.Throws<InvalidOperationException>(() => Service([]).SyncSelectedGames(Options, [game]));
        Assert.Equal(before, File.ReadAllBytes(Vdf));
    }

    [Fact]
    public void AProductPrefixDoesNotAuthorizeRetargetingAnotherShortcut()
    {
        var longer = Entry(12, "com.epicgames.launcher://apps/ItemTwo", "Epic Games");
        ShortcutsVdfStore.Save(Vdf, [longer], null);
        var game = Game("com.epicgames.launcher://apps/Item", "Epic Games");
        Assert.True(Service([game]).SyncSelectedGames(Options, [game]).Success);
        var saved = Saved();
        Assert.Equal(2, saved.Count);
        Assert.Equal(longer.LaunchOptions, saved.Single(s => s.AppId == 12).LaunchOptions);
    }

    [Fact]
    public void DuplicateProductsCannotBeModifiedByPickingTheFirstShortcut()
    {
        ShortcutsVdfStore.Save(Vdf, [Entry(12, Epic, "Epic Games"), Entry(13, Epic, "Epic Games")], null);
        var before = File.ReadAllBytes(Vdf);
        var game = Game(Epic, "Epic Games");
        var sync = Service([game]);
        Assert.Throws<InvalidOperationException>(() => sync.Sync(Options));
        Assert.Throws<InvalidOperationException>(() => sync.SyncSelectedGames(Options, [game]));
        Assert.Equal(before, File.ReadAllBytes(Vdf));
    }

    [Fact]
    public void RemoveIsScopedToOneUniqueAppIdWithoutNameFallback()
    {
        ShortcutsVdfStore.Save(Vdf, [Entry(12, Ea, "EA App"), Entry(13, Epic, "Epic Games")], null);
        var service = Service([]);
        var requested = new InstalledGame { Title = "Example" };
        Assert.Equal(0, service.RemoveShortcut(Options, requested).RemovedShortcutsCount);
        requested.AppId = 14;
        Assert.Equal(0, service.RemoveShortcut(Options, requested).RemovedShortcutsCount);
        requested.AppId = 13;
        Assert.Equal(1, service.RemoveShortcut(Options, requested).RemovedShortcutsCount);
        Assert.Equal(12u, Assert.Single(Saved()).AppId);
    }

    [Fact]
    public void ExternalEditAfterScanningSurvivesFinalCommit()
    {
        ShortcutsVdfStore.Save(Vdf, [], null);
        var changed = VdfBinaryWriter.WriteShortcuts([Entry(33, Ea, "EA App")]);
        var service = Service([Game(Epic, "Epic Games")], () =>
        {
            if (Directory.EnumerateFiles(Path.GetDirectoryName(Vdf)!, "shortcuts.vdf.*.tmp").Any())
                File.WriteAllBytes(Vdf, changed);
            return 42;
        });
        Assert.Throws<ShortcutRevisionConflictException>(() => service.Sync(Options));
        Assert.Equal(changed, File.ReadAllBytes(Vdf));
        Assert.False(File.Exists(Vdf + ".bak"));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
