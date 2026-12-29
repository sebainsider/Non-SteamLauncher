using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NonSteamLauncher.Sync;
using NonSteamLauncher.Sync.Steam;
using NonSteamLauncher.Sync.UI;
using Xunit;

namespace NonSteamLauncher.Tests;

[Collection("WpfUi")]
public class SteamSyncManualAndRemovalTests
{
    private sealed class FakeRegistry : IRegistryReader
    {
        public string? GetValue(string keyPath, string valueName) => null;
        public string[] GetSubKeyNames(string keyPath) => Array.Empty<string>();
        public (string? DisplayName, string? InstallLocation) GetUninstallInfo(string subKeyName) => (null, null);
    }

    private sealed class FixedScanner(IReadOnlyList<InstalledGame> games) : IScanner
    {
        public string ScannerName => "Test";
        public IReadOnlyList<InstalledGame> Scan() => games;
    }

    [Fact]
    public void ScopedSyncWritesOneProfileAndRejectsStaleOrUnreadableTargets()
    {
        var root = Directory.CreateTempSubdirectory("nsl-profile-");
        try
        {
            uint active = 42;
            string Vdf(uint id) => Path.Combine(root.FullName, "userdata", id.ToString(), "config", "shortcuts.vdf");
            ShortcutsVdfStore.Save(Vdf(42), [], expected: null);
            ShortcutsVdfStore.Save(Vdf(99), [new SteamShortcut { AppId = 10, AppName = "Private" }], expected: null);
            var untouched = File.ReadAllBytes(Vdf(99));
            var game = new InstalledGame { Title = "Example", Launcher = "GOG Galaxy", LaunchUri = "goggalaxy://example" };
            var options = new Options { SteamPath = root.FullName, SkipArtwork = true, WrapperExePath = Path.Combine(root.FullName, "Wrapper.exe") };
            var locator = new SteamLocator(new FakeRegistry(), new Logger(false), () => active);
            var service = new SteamSyncService(new GameDetector([new FixedScanner([game])]), locator, new Logger(false));

            Assert.True(service.Sync(options).Success);
            Assert.Equal("Example", Assert.Single(ShortcutsVdfStore.ReadComplete(File.ReadAllBytes(Vdf(42)))).AppName);
            Assert.Equal(untouched, File.ReadAllBytes(Vdf(99)));
            active = 99;
            Assert.Throws<InvalidOperationException>(() => service.Sync(options));
            active = 42;
            var partial = File.ReadAllBytes(Vdf(42))[..^1];
            File.WriteAllBytes(Vdf(42), partial);
            Assert.Throws<InvalidDataException>(() => service.Sync(options));
            Assert.Equal(partial, File.ReadAllBytes(Vdf(42)));
            Assert.Equal(untouched, File.ReadAllBytes(Vdf(99)));
            Assert.Throws<InvalidOperationException>(() => new SteamLocator(activeProfile: () => 0));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sync_UsesSteamForDirectGamesAndPreservesLauncherArguments(bool selected)
    {
        var root = Directory.CreateTempSubdirectory("nsl-launch-");
        try
        {
            string shortcutPath = Path.Combine(root.FullName, "userdata", "12345678", "config", "shortcuts.vdf");
            var dir = root.CreateSubdirectory("GOG Games").FullName;
            var wrapper = Path.Combine(root.FullName, "BigPicturePlus.exe");
            var games = new List<InstalledGame>();
            foreach (string name in new[] { "Existing", "Fresh", "Custom" })
            {
                var exe = Path.Combine(dir, name + ".exe");
                File.WriteAllText(exe, "");
                games.Add(new InstalledGame { Title = name, Launcher = "GOG Galaxy", LaunchUri = exe, ExecutablePath = exe });
            }
            const string storeUri = "com.epicgames.launcher://apps/Item?action=launch";
            games.Add(new InstalledGame { Title = "Store", Launcher = "Epic Games", LaunchUri = storeUri });
            ShortcutsVdfStore.Save(shortcutPath, [
                new SteamShortcut { AppId = 2147589001, AppName = "Existing", Exe = wrapper,
                    LaunchOptions = SteamSyncService.BuildLaunchOptions(games[0].LaunchUri), LastPlayTime = 123 },
                new SteamShortcut { AppId = 2147589002, AppName = "Custom", Exe = games[2].LaunchUri,
                    LaunchOptions = "--play", StartDir = root.FullName }
            ], expected: null);
            var options = new Options { SteamPath = root.FullName, WrapperExePath = wrapper, SkipArtwork = true };
            var service = new SteamSyncService(new GameDetector([new FixedScanner(games)]),
                new SteamLocator(new FakeRegistry(), new Logger(false)), new Logger(false));
            var result = selected ? service.SyncSelectedGames(options, games) : service.Sync(options);
            Assert.True(result.Success);
            var bytes = File.ReadAllBytes(shortcutPath);
            var saved = VdfBinaryReader.ReadShortcuts(bytes).ToDictionary(s => s.AppName);
            Assert.Equal(4, saved.Count);
            foreach (var game in games.Take(2))
            {
                var shortcut = saved[game.Title];
                Assert.Equal($"\"{game.LaunchUri}\"", shortcut.Exe);
                Assert.Equal($"\"{dir}\"", shortcut.StartDir);
                Assert.Empty(shortcut.LaunchOptions);
            }
            Assert.Equal(2147589001u, saved["Existing"].AppId);
            Assert.Equal(123, saved["Existing"].LastPlayTime);
            Assert.Equal("--play", saved["Custom"].LaunchOptions);
            Assert.Equal(root.FullName, saved["Custom"].StartDir);
            Assert.Equal($"\"{wrapper}\"", saved["Store"].Exe);
            Assert.Equal(SteamSyncService.BuildLaunchOptions(storeUri), saved["Store"].LaunchOptions);
            Assert.Empty(service.Inspect(options).PendingGames);
            saved["Store"].LaunchOptions = $"--launch \"{storeUri}\" --timeout 120";
            ShortcutsVdfStore.Save(shortcutPath, saved.Values.ToList(), bytes);
            bytes = File.ReadAllBytes(shortcutPath);
            Assert.True(service.Sync(options).Success);
            Assert.Equal(bytes, File.ReadAllBytes(shortcutPath));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Inspect_DiscoversManualExternalShortcuts_InShortcutsVdf()
    {
        string tempSteamDir = Path.Combine(Path.GetTempPath(), $"nsl_steam_test_{Guid.NewGuid():N}");
        string profileDir = Path.Combine(tempSteamDir, "userdata", "12345678");
        string configDir = Path.Combine(profileDir, "config");
        Directory.CreateDirectory(configDir);

        try
        {
            var initialShortcuts = new List<SteamShortcut>
            {
                new SteamShortcut
                {
                    AppName = "Hollow Knight",
                    Exe = "\"C:\\Games\\HollowKnight\\hollow_knight.exe\"",
                    StartDir = "\"C:\\Games\\HollowKnight\"",
                    AppId = 2147589001,
                    Tags = new List<string> { "Indie" }
                },
                new SteamShortcut
                {
                    AppName = "Dolphin Emulator",
                    Exe = "C:\\Emulators\\Dolphin.exe",
                    StartDir = "C:\\Emulators",
                    AppId = 2147589002,
                    Tags = new List<string>() // Empty tags -> should default to "Manual"
                }
            };

            byte[] vdfData = VdfBinaryWriter.WriteShortcuts(initialShortcuts);
            File.WriteAllBytes(Path.Combine(configDir, "shortcuts.vdf"), vdfData);

            var locator = new SteamLocator(new FakeRegistry(), new Logger(false));
            var syncService = new SteamSyncService(steamLocator: locator, logger: new Logger(false));

            var options = new Options
            {
                SteamPath = tempSteamDir
            };

            var inspectResult = syncService.Inspect(options);

            Assert.True(inspectResult.Success);
            Assert.Equal(2, inspectResult.ExistingGames.Count);

            var hollowKnight = inspectResult.ExistingGames.FirstOrDefault(g => g.Title == "Hollow Knight");
            Assert.NotNull(hollowKnight);
            Assert.Equal("Indie", hollowKnight.Launcher);
            Assert.True(hollowKnight.IsManualShortcut);
            Assert.Equal("C:\\Games\\HollowKnight\\hollow_knight.exe", hollowKnight.ExecutablePath);

            var dolphin = inspectResult.ExistingGames.FirstOrDefault(g => g.Title == "Dolphin Emulator");
            Assert.NotNull(dolphin);
            Assert.Equal("Manual", dolphin.Launcher);
            Assert.True(dolphin.IsManualShortcut);
            Assert.Equal("C:\\Emulators\\Dolphin.exe", dolphin.ExecutablePath);
        }
        finally
        {
            if (Directory.Exists(tempSteamDir))
            {
                Directory.Delete(tempSteamDir, recursive: true);
            }
        }
    }

    [Fact]
    public void RemoveShortcut_DeletesShortcutAndArtwork_FromDisk()
    {
        string tempSteamDir = Path.Combine(Path.GetTempPath(), $"nsl_steam_remove_test_{Guid.NewGuid():N}");
        string profileDir = Path.Combine(tempSteamDir, "userdata", "98765432");
        string configDir = Path.Combine(profileDir, "config");
        string gridDir = Path.Combine(configDir, "grid");
        Directory.CreateDirectory(gridDir);

        try
        {
            uint appId = 2233445566;
            var initialShortcuts = new List<SteamShortcut>
            {
                new SteamShortcut
                {
                    AppName = "Game to Remove",
                    Exe = "\"C:\\Games\\RemoveMe\\game.exe\"",
                    StartDir = "\"C:\\Games\\RemoveMe\"",
                    AppId = appId,
                    Tags = new List<string> { "Manual" }
                },
                new SteamShortcut
                {
                    AppName = "Game to Keep",
                    Exe = "\"C:\\Games\\KeepMe\\game.exe\"",
                    StartDir = "\"C:\\Games\\KeepMe\"",
                    AppId = 3344556677,
                    Tags = new List<string> { "Manual" }
                }
            };

            string shortcutsPath = Path.Combine(configDir, "shortcuts.vdf");
            File.WriteAllBytes(shortcutsPath, VdfBinaryWriter.WriteShortcuts(initialShortcuts));

            // Create fake artwork in grid directory
            string posterPath = Path.Combine(gridDir, $"{appId}p.jpg");
            string bannerPath = Path.Combine(gridDir, $"{appId}.jpg");
            string heroPath = Path.Combine(gridDir, $"{appId}_hero.png");
            string logoPath = Path.Combine(gridDir, $"{appId}_logo.png");
            string keepPosterPath = Path.Combine(gridDir, "3344556677p.jpg");

            File.WriteAllText(posterPath, "dummy poster");
            File.WriteAllText(bannerPath, "dummy banner");
            File.WriteAllText(heroPath, "dummy hero");
            File.WriteAllText(logoPath, "dummy logo");
            File.WriteAllText(keepPosterPath, "keep poster");

            var locator = new SteamLocator(new FakeRegistry(), new Logger(false));
            var syncService = new SteamSyncService(steamLocator: locator, logger: new Logger(false));

            var options = new Options
            {
                SteamPath = tempSteamDir
            };

            var toRemove = new InstalledGame
            {
                Title = "Game to Remove",
                AppId = appId
            };

            var removeResult = syncService.RemoveShortcut(options, toRemove);

            Assert.Equal(1, removeResult.RemovedShortcutsCount);
            Assert.Single(removeResult.RemovedGames);
            Assert.Equal("Game to Remove", removeResult.RemovedGames[0].Title);

            // Verify shortcuts.vdf on disk
            var updatedShortcuts = VdfBinaryReader.ReadShortcuts(File.ReadAllBytes(shortcutsPath));
            Assert.Single(updatedShortcuts);
            Assert.Equal("Game to Keep", updatedShortcuts[0].AppName);

            // Verify backup exists
            Assert.True(File.Exists(Path.Combine(configDir, "shortcuts.vdf.bak")));

            // Verify artwork for removed game is deleted
            Assert.False(File.Exists(posterPath));
            Assert.False(File.Exists(bannerPath));
            Assert.False(File.Exists(heroPath));
            Assert.False(File.Exists(logoPath));

            // Verify artwork for kept game still exists
            Assert.True(File.Exists(keepPosterPath));
        }
        finally
        {
            if (Directory.Exists(tempSteamDir))
            {
                Directory.Delete(tempSteamDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SyncStatusWindow_RequestDeleteGame_OpensDialogAndExecutesCallback()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var existingGame = new InstalledGame
                {
                    Title = "Custom Game",
                    Launcher = "Manual",
                    ExecutablePath = "C:\\Games\\Custom.exe",
                    AppId = 123456
                };

                var result = new SteamSyncResult
                {
                    Success = true,
                    ExistingGames = new List<InstalledGame> { existingGame }
                };

                bool removedCallbackFired = false;
                var win = new SyncStatusWindow(
                    result,
                    onRemoveGame: g =>
                    {
                        removedCallbackFired = true;
                        return new SteamSyncResult { Success = true, ExistingGames = new List<InstalledGame>() };
                    });

                win.Show();

                Assert.Single(win.GameItems);
                var item = win.GameItems[0];
                Assert.True(item.IsSynced);

                // Request delete
                win.RequestDeleteGame(item);
                Assert.True(win.IsDeleteDialogVisible);

                // Confirm delete
                win.ConfirmDelete();
                Assert.False(win.IsDeleteDialogVisible);
                Assert.True(removedCallbackFired);

                win.Close();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error != null)
        {
            throw new Exception($"SyncStatusWindow delete test failed: {error}", error);
        }
    }
}
