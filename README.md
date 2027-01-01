# Non-Steam Launcher 🚀

<p align="center">
  <img src="NonSteamLauncher/Assets/Icons/NonSteamLauncher.png" width="128" alt="Non-Steam Launcher Icon" /><br>
  <strong>v1.10.1</strong><br>
  <em>The seamless bridge between third-party PC launchers and Steam.</em>
</p>

<p align="center">
  <a href="README.md"><strong>English</strong></a> | 
  <a href="README.es.md"><strong>Español</strong></a>
</p>

## 📸 Interface Preview

<p align="center">
  <img src="docs/images/non-steam-launcher-ui.png" alt="Non-Steam Launcher UI" width="760" />
</p>

---

**Non-Steam Launcher** is a lightweight .NET 10 Windows utility that automatically detects and syncs games installed across third-party launchers (**Epic Games Store, EA App, Ubisoft Connect, Battle.net, GOG Galaxy, and Xbox / PC Game Pass**) directly into your **Steam** library, complete with artwork.

It also solves Steam's playtime tracking issue by monitoring the real game process instead of the background launcher client.

---

## ✨ Key Highlights

- 🎮 **Full Controller & Joystick Support**: Seamlessly navigate and control the entire interface from your couch with **any gamepad** (Xbox, PlayStation DualSense / DualShock, Nintendo Switch Pro Controller, or generic XInput/DirectInput controllers) with dynamic, native button glyphs.
- 🛋️ **1-Click Couch Gaming**: Simply double-click `NonSteamLauncher.exe` to automatically scan and import all your games into Steam without manual setup.
- 🎨 **Automated Artwork via SteamGridDB**: Downloads official vertical covers, hero banners, logos, and icons straight into Steam's grid cache.
- 🖼️ **Modern Fluent 2 UI**: Clean, native Windows 11 design adaptive to Light/Dark mode, system accent colors, and multiple languages (English & Spanish).
- 🧠 **Smart Auto-Detect**: Ignores background launcher processes (`EpicGamesLauncher`, `EADesktop`, `UbisoftConnect`, etc.) and automatically tracks the real game executable.
- ⏱️ **Accurate Steam Playtime**: Keeps Steam's status as "In-Game" until you genuinely quit the game, recording your real gameplay hours.
- 🛡️ **Non-Destructive & Safe**: Creates an automatic backup of `shortcuts.vdf` before saving and preserves all your existing non-Steam shortcuts.

---

## ⚡ Quick Start

### 1. Automatic Sync (Recommended)
Simply double-click `NonSteamLauncher.exe` or run it from the terminal:

```cmd
NonSteamLauncher.exe
```

#### Common Sync Options:
```cmd
# Set your SteamGridDB API key to enable automated artwork downloading
NonSteamLauncher.exe --sgdb-key "YOUR_API_KEY"

# Silent background sync (no UI popup)
NonSteamLauncher.exe --silent

# Preview detected games in terminal without writing to Steam
NonSteamLauncher.exe --list-games

# List all Non-Steam shortcuts currently present in Steam (including manual)
NonSteamLauncher.exe --list-steam

# Remove a shortcut and its artwork from Steam
NonSteamLauncher.exe --remove "Game Title"

# Sync shortcuts without downloading artwork/images
NonSteamLauncher.exe --no-artwork
```

---

### 2. Manual Game Launch (Via Steam)
You can also use Non-Steam Launcher directly as a wrapper inside Steam shortcuts:

```cmd
NonSteamLauncher.exe "com.epicgames.launcher://apps/Item?action=launch" --close-launcher --disable-overlay
```

---

## 📋 Command-Line Options

| Option | Aliases | Description |
|---|---|---|
| `--sync-steam` | `--sync` | Scans and syncs installed games into Steam (*default when run without arguments*). |
| `--list-games` | `--scan` | Displays detected games in terminal without altering Steam. |
| `--list-steam` | `--list-shortcuts` | Lists all Non-Steam shortcuts currently present in Steam (including manual/external). |
| `--remove` | `--delete`, `--remove-shortcut` | Removes a shortcut and its downloaded artwork from Steam `shortcuts.vdf`. |
| `--sgdb-key` | `-k`, `--api-key` | Saves and uses your SteamGridDB API key for automatic artwork downloads. |
| `--no-artwork` | `--no-images` | Skips downloading covers, heroes, logos, and icons. |
| `--silent` | `-q`, `--quiet`, `--no-ui` | Runs silently without displaying the completion dialog. |
| `--steam-path` | `--steam` | Custom Steam installation path (auto-detected if omitted). |
| `--dry-run` | | Simulates sync without modifying disk files. |
| `--launch` | `-l` | Launcher URI, command line, or executable path to start and track. |
| `--process` | `-p` | Explicit process name to track (bypasses auto-detection). |
| `--close-launcher`| `-c` | Closes a launcher and its helpers only when they can be traced to this launch. Existing clients stay open. |
| `--disable-overlay`| `-o` | Disables recognized EOS overlay processes belonging to this launch. |
| `--sync-delay` | `-d`, `-s` | Seconds to wait after the game exits before closing launcher (allows cloud sync). |
| `--help` | `-h`, `/?` | Shows usage instructions. |

---

## 🛠️ Building from Source

Build with the **.NET 10 SDK** for Windows x64. The single-file executable requires the .NET 10 Desktop Runtime (x64).

```bash
# Run test suite
dotnet test NonSteamLauncher.sln

# Publish optimized single-file binary
dotnet publish NonSteamLauncher/NonSteamLauncher.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

---

## 📄 License
Released under the **MIT License**. Free for personal and commercial use.
