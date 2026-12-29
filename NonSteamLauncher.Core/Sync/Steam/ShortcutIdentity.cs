using System.Text.RegularExpressions;

namespace NonSteamLauncher.Sync.Steam;

/// <summary>Resolve a Steam shortcut without treating a display name as a store product.</summary>
internal static class ShortcutIdentity
{
    private static readonly StringComparer Eq = StringComparer.OrdinalIgnoreCase;

    internal static uint Id(SteamShortcut s) =>
        s.AppId != 0 ? s.AppId : SteamCrc32.GenerateAppId(s.Exe, s.AppName);

    private static string Store(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "epic" or "epic games" or "epic games store" => "epic",
        "ea" or "ea app" or "origin" => "ea",
        "gog" or "gog galaxy" => "gog",
        "ubisoft" or "uplay" or "ubisoft connect" => "ubisoft",
        "battle.net" or "battlenet" => "battlenet",
        "xbox" or "game pass" or "microsoft store" => "xbox",
        _ => ""
    };

    // Read one complete option so a product prefix cannot match a different URI.
    private static readonly Regex LaunchTarget = new(
        """(?:^|\s)(?:--launch|-l)(?:\s+|=)(?:"(?<target>[^"]+)"|'(?<target>[^']+)'|(?<target>[^\s'"]+))(?=\s|$)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static string Target(SteamShortcut shortcut)
    {
        var args = shortcut.LaunchOptions.Trim();
        var launch = LaunchTarget.Match(args);
        if (launch.Success) return launch.Groups["target"].Value;
        if (DesktopShortcutScanner.DetectLauncherFromUri(args) != null) return args;
        return SteamSyncService.IsManagedWrapperExe(shortcut.Exe) ? "" : shortcut.Exe.Trim('"', '\'');
    }

    internal static bool SameLaunchTarget(SteamShortcut shortcut, string target) =>
        Eq.Equals(Canonical(Target(shortcut)), Canonical(target));

    private static string Canonical(string? target)
    {
        var value = target?.Trim().Trim('"', '\'') ?? "";
        const string epic = "com.epicgames.launcher://apps/";
        if (!value.StartsWith(epic, StringComparison.OrdinalIgnoreCase)) return value;
        // The catalog tuple identifies the app. Epic can change silent/launch flags.
        int query = value.IndexOf('?');
        return epic + Uri.UnescapeDataString((query < 0 ? value : value[..query])[epic.Length..]).TrimEnd('/');
    }

    internal static string Key(InstalledGame game)
    {
        var target = Canonical(game.LaunchUri);
        if (target.Length == 0) target = Canonical(game.ExecutablePath);
        if (target.Length == 0) target = game.Title.Trim();
        var store = Store(game.Launcher);
        return (store.Length == 0 ? game.Launcher : store) + "\0" + target;
    }

    private static bool CompatibleStore(SteamShortcut shortcut, string target, InstalledGame game)
    {
        var wanted = Store(game.Launcher);
        if (wanted.Length == 0) return true;
        var native = Store(DesktopShortcutScanner.DetectLauncherFromUri(target));
        if (native.Length > 0) return native == wanted;
        return !shortcut.Tags.Select(Store).Any(store => store.Length > 0 && store != wanted);
    }

    internal static bool Matches(SteamShortcut shortcut, InstalledGame game)
    {
        var target = Canonical(Target(shortcut));
        if (!CompatibleStore(shortcut, target, game)) return false;
        var uri = Canonical(game.LaunchUri);
        var exe = Canonical(game.ExecutablePath);
        if (uri.Length > 0 || exe.Length > 0)
            return target.Length > 0 && (Eq.Equals(target, uri) || Eq.Equals(target, exe));

        // Old callers may have only a title. A supplied id still constrains this match.
        return game.Title.Length > 0 ? Eq.Equals(shortcut.AppName.Trim(), game.Title.Trim()) : game.AppId is > 0;
    }

    internal static SteamShortcut? Find(IReadOnlyList<SteamShortcut> shortcuts, InstalledGame game,
        uint requestedId = 0, bool forSync = false)
    {
        var id = requestedId != 0 ? requestedId : game.AppId.GetValueOrDefault();
        if (id != 0 && game.AppId is > 0 && game.AppId != id) return null;

        SteamShortcut? match = null;
        foreach (var shortcut in shortcuts)
        {
            if (id != 0 ? Id(shortcut) != id : !Matches(shortcut, game)) continue;
            if (match != null)
            {
                if (forSync) throw new InvalidOperationException($"Ambiguous Steam shortcut for '{game.Title}'.");
                return null;
            }
            match = shortcut;
        }

        if (id != 0 && (match is null || !Matches(match, game)))
        {
            if (forSync) throw new InvalidOperationException($"Steam shortcut for '{game.Title}' changed. Refresh the library.");
            return null;
        }
        if (match != null && id == 0 && shortcuts.Any(s => s != match && Id(s) == Id(match)))
        {
            if (forSync) throw new InvalidOperationException($"Duplicate Steam AppID for '{game.Title}'.");
            return null;
        }
        return match;
    }
}
