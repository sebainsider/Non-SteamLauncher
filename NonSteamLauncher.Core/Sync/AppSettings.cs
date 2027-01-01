using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NonSteamLauncher.Sync;

public class AppSettings
{
    [JsonPropertyName("steamGridDbApiKey")]
    public string? SteamGridDbApiKey { get; set; }

    [JsonPropertyName("downloadArtwork")]
    public bool DownloadArtwork { get; set; } = true;

    [JsonPropertyName("language")]
    public string? Language { get; set; } = "es";

    public static string GetDefaultSettingsFilePath()
    {
        try
        {
            string baseDir = AppContext.BaseDirectory;
            if (!string.IsNullOrEmpty(baseDir))
            {
                string portablePath = Path.Combine(baseDir, "settings.json");
                if (File.Exists(portablePath))
                {
                    return portablePath;
                }
            }
        }
        catch { }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData))
        {
            localAppData = AppContext.BaseDirectory;
        }

        return Path.Combine(localAppData, "NonSteamLauncher", "settings.json");
    }

    public static AppSettings Load(string? customFilePath = null, bool allowExternal = true)
        => Load(customFilePath, allowExternal, GetDefaultSettingsFilePath,
            () => Environment.GetEnvironmentVariable("STEAMGRIDDB_API_KEY"), TryReadBoilrApiKey);

    internal static AppSettings Load(string? customFilePath, bool allowExternal,
        Func<string> defaultPath, Func<string?> environmentKey, Func<string?> boilrKey)
    {
        // Embedded clients can isolate their own settings from the standalone
        // app's portable and per-user profiles, environment and BoilR.
        bool custom = !string.IsNullOrWhiteSpace(customFilePath);
        if (!custom && !allowExternal) return new AppSettings();
        var settings = ReadFile(custom ? customFilePath! : defaultPath());
        if (!allowExternal || !string.IsNullOrWhiteSpace(settings.SteamGridDbApiKey)) return settings;

        // Recover only the key when the host permits it. Do not import language
        // or artwork preferences from another application.
        string? key = custom ? ReadFile(defaultPath()).SteamGridDbApiKey : null;
        if (string.IsNullOrWhiteSpace(key)) key = environmentKey();
        if (string.IsNullOrWhiteSpace(key)) key = boilrKey();
        if (!string.IsNullOrWhiteSpace(key)) settings.SteamGridDbApiKey = key.Trim();
        return settings;
    }

    private static AppSettings ReadFile(string path)
    {
        var settings = new AppSettings();

        if (File.Exists(path))
        {
            try
            {
                string json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null)
                {
                    settings = loaded;
                }
            }
            catch
            {
                // Ignore malformed settings file and use defaults
            }
        }

        return settings;
    }

    public void Save(string? customFilePath = null)
    {
        string path = !string.IsNullOrWhiteSpace(customFilePath)
            ? customFilePath
            : GetDefaultSettingsFilePath();

        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var jsonOptions = new JsonSerializerOptions
            {
                WriteIndented = true
            };
            string json = JsonSerializer.Serialize(this, jsonOptions);
            File.WriteAllText(path, json);
        }
        catch
        {
            // Ignore write errors in restricted environments
        }
    }

    public static string? TryReadBoilrApiKey()
    {
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(appData))
                return null;

            string boilrConfig = Path.Combine(appData, "boilr", "config.toml");
            if (!File.Exists(boilrConfig))
                return null;

            string content = File.ReadAllText(boilrConfig);
            var match = Regex.Match(content, @"auth_key\s*=\s*[""']([a-zA-Z0-9]{16,64})[""']", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                return match.Groups[1].Value.Trim();
            }
        }
        catch { }

        return null;
    }
}
