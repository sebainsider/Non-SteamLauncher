using NonSteamLauncher.Sync.Steam;
using Xunit;

namespace NonSteamLauncher.Tests;

public class ShortcutsVdfStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nsl-vdfstore-" + Guid.NewGuid().ToString("N"));
    private string VdfPath => Path.Combine(_dir, "shortcuts.vdf");

    public ShortcutsVdfStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static SteamShortcut Shortcut(string name) => new()
    {
        AppId = SteamCrc32.GenerateAppId("\"C:\\Tools\\BigPicturePlus.exe\"", name),
        AppName = name,
        Exe = "\"C:\\Tools\\BigPicturePlus.exe\"",
        StartDir = "\"C:\\Tools\\\"",
        LaunchOptions = $"--launch \"{name}\""
    };

    [Fact]
    public void TryLoad_MissingFile_IsAnEmptyLibrary()
    {
        Assert.True(ShortcutsVdfStore.TryLoad(VdfPath, out var shortcuts, out var error));
        Assert.Empty(shortcuts);
        Assert.Null(error);
    }

    [Fact]
    public void TryLoad_CorruptFile_FailsInsteadOfReturningEmpty()
    {
        File.WriteAllBytes(VdfPath, new byte[] { 0x42, 0x41, 0x44, 0x00, 0x01, 0x02 });

        Assert.False(ShortcutsVdfStore.TryLoad(VdfPath, out var shortcuts, out var error));
        Assert.Empty(shortcuts);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Save_RoundTripsAndLeavesNoTempFile()
    {
        ShortcutsVdfStore.Save(VdfPath, new List<SteamShortcut> { Shortcut("Alan Wake 2"), Shortcut("Hades II") });

        Assert.True(ShortcutsVdfStore.TryLoad(VdfPath, out var loaded, out _));
        Assert.Equal(new[] { "Alan Wake 2", "Hades II" }, loaded.Select(s => s.AppName).ToArray());
        Assert.False(File.Exists(VdfPath + ".tmp"));
    }

    [Fact]
    public void Save_KeepsPreviousContentAsBackup()
    {
        ShortcutsVdfStore.Save(VdfPath, new List<SteamShortcut> { Shortcut("First") });
        ShortcutsVdfStore.Save(VdfPath, new List<SteamShortcut> { Shortcut("First"), Shortcut("Second") });

        string backup = ShortcutsVdfStore.BackupPath(VdfPath, 0);
        Assert.True(File.Exists(backup));
        Assert.True(ShortcutsVdfStore.TryLoad(backup, out var previous, out _));
        Assert.Equal(new[] { "First" }, previous.Select(s => s.AppName).ToArray());
    }

    [Fact]
    public void Save_RotatesBackupsUpToTheGenerationLimit()
    {
        for (int i = 0; i < ShortcutsVdfStore.BackupGenerations + 3; i++)
        {
            var list = Enumerable.Range(0, i + 1).Select(n => Shortcut($"Game {n}")).ToList();
            ShortcutsVdfStore.Save(VdfPath, list);
        }

        for (int generation = 0; generation < ShortcutsVdfStore.BackupGenerations; generation++)
            Assert.True(File.Exists(ShortcutsVdfStore.BackupPath(VdfPath, generation)), $"missing generation {generation}");

        Assert.False(File.Exists(ShortcutsVdfStore.BackupPath(VdfPath, ShortcutsVdfStore.BackupGenerations)));

        // The newest backup is the state right before the last save.
        Assert.True(ShortcutsVdfStore.TryLoad(ShortcutsVdfStore.BackupPath(VdfPath, 0), out var newest, out _));
        Assert.Equal(ShortcutsVdfStore.BackupGenerations + 2, newest.Count);
    }

    [Fact]
    public void Save_IdenticalContent_DoesNotBurnABackupGeneration()
    {
        var list = new List<SteamShortcut> { Shortcut("Only") };
        ShortcutsVdfStore.Save(VdfPath, list);
        ShortcutsVdfStore.Save(VdfPath, list);

        Assert.False(File.Exists(ShortcutsVdfStore.BackupPath(VdfPath, 0)));
    }

    [Fact]
    public void Save_DoesNotBackUpACorruptFile()
    {
        ShortcutsVdfStore.Save(VdfPath, new List<SteamShortcut> { Shortcut("Good") });
        ShortcutsVdfStore.Save(VdfPath, new List<SteamShortcut> { Shortcut("Good"), Shortcut("Better") });
        byte[] goodBackup = File.ReadAllBytes(ShortcutsVdfStore.BackupPath(VdfPath, 0));

        File.WriteAllBytes(VdfPath, new byte[] { 0x42, 0x41, 0x44, 0x00 });
        ShortcutsVdfStore.Save(VdfPath, new List<SteamShortcut> { Shortcut("Recovered") });

        Assert.Equal(goodBackup, File.ReadAllBytes(ShortcutsVdfStore.BackupPath(VdfPath, 0)));
    }

    [Theory]
    [InlineData(".png", ".png")]
    [InlineData("PNG", ".png")]
    [InlineData(".jpeg", ".jpg")]
    [InlineData(" .ico ", ".ico")]
    [InlineData(".exe", null)]
    [InlineData("\\..\\..\\evil.exe", null)]
    [InlineData("/../x.png", null)]
    [InlineData(".png\\..\\x.bat", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NormalizeArtworkExtension_OnlyAcceptsKnownImageExtensions(string? input, string? expected)
    {
        Assert.Equal(expected, SteamArtworkService.NormalizeArtworkExtension(input));
    }

    [Theory]
    [InlineData("123p.png", true)]
    [InlineData("123_hero.jpg", true)]
    [InlineData("..\\123.png", false)]
    [InlineData("sub/123.png", false)]
    [InlineData("123..png", false)]
    [InlineData("", false)]
    public void IsSafeAssetFileName_RejectsAnythingThatLeavesTheGridFolder(string fileName, bool expected)
    {
        Assert.Equal(expected, SteamArtworkService.IsSafeAssetFileName(_dir, fileName));
    }

    [Theory]
    [InlineData("https://cdn2.steamgriddb.com/grid/a.png", true)]
    [InlineData("http://example.com/a.png", true)]
    [InlineData("file:///C:/Windows/win.ini", false)]
    [InlineData("C:\\Windows\\win.ini", false)]
    [InlineData("", false)]
    public void IsHttpUrl_OnlyAllowsWebUrls(string url, bool expected)
    {
        Assert.Equal(expected, SteamArtworkService.IsHttpUrl(url));
    }
}
