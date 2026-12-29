namespace NonSteamLauncher.Sync.Steam;

/// <summary>
/// The only place that reads and writes Steam's <c>shortcuts.vdf</c>.
///
/// That file is the user's whole Non-Steam library and Steam keeps no copy of it, so the rules are:
///   * A file that exists but cannot be parsed is never treated as "empty". Callers get a failure
///     and must leave that profile alone; rewriting it would erase every shortcut the user has.
///   * Writes are atomic (temp file + rename), so a crash or power cut cannot leave a half file.
///   * What is about to be written is parsed back first; output that does not round-trip is rejected.
///   * Several generations of backups are kept, and a backup is only taken from a readable file.
/// </summary>
public static class ShortcutsVdfStore
{
    // The low-level reader accepts EOF between records. A file used for editing
    // must include the closing marker after the shortcuts map.
    public static List<SteamShortcut> ReadComplete(byte[] data)
    {
        using var stream = new MemoryStream(data, writable: false);
        var shortcuts = VdfBinaryReader.ReadShortcuts(stream);
        if (stream.Position != stream.Length - 1 || stream.ReadByte() != 0x08)
            throw new InvalidDataException("Incomplete or unsupported Steam shortcuts file.");
        return shortcuts;
    }

    /// <summary>Number of rotated backups kept next to shortcuts.vdf (.bak, .bak.1 ... .bak.N-1).</summary>
    public const int BackupGenerations = 5;

    /// <summary>
    /// Loads the shortcuts at <paramref name="shortcutsPath"/>.
    /// A missing or zero-length file is a valid empty library. Any read or parse error returns
    /// false, and the caller must not write the file.
    /// </summary>
    public static bool TryLoad(string shortcutsPath, out List<SteamShortcut> shortcuts, out string? error)
    {
        shortcuts = new List<SteamShortcut>();
        error = null;

        try
        {
            if (!File.Exists(shortcutsPath))
                return true;

            byte[] data = File.ReadAllBytes(shortcutsPath);
            if (data.Length == 0)
                return true;

            shortcuts = ReadComplete(data);
            return true;
        }
        catch (Exception ex)
        {
            shortcuts = new List<SteamShortcut>();
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Atomically replaces <paramref name="shortcutsPath"/> with <paramref name="shortcuts"/>,
    /// rotating backups of the previous content. Throws when the data cannot be written safely;
    /// in that case the existing file is left untouched.
    /// </summary>
    public static void Save(string shortcutsPath, List<SteamShortcut> shortcuts)
    {
        ArgumentNullException.ThrowIfNull(shortcuts);

        byte[] output = VdfBinaryWriter.WriteShortcuts(shortcuts);

        // Never put bytes on disk that our own reader cannot load back.
        List<SteamShortcut> roundTrip = VdfBinaryReader.ReadShortcuts(output);
        if (roundTrip.Count != shortcuts.Count)
        {
            throw new InvalidDataException(
                $"Refusing to write shortcuts.vdf: {shortcuts.Count} shortcut(s) serialized but {roundTrip.Count} read back.");
        }

        string? directory = Path.GetDirectoryName(shortcutsPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        if (File.Exists(shortcutsPath))
        {
            byte[] current = File.ReadAllBytes(shortcutsPath);
            if (current.AsSpan().SequenceEqual(output))
                return;

            RotateBackups(shortcutsPath, current);
        }

        string tempPath = shortcutsPath + ".tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(output, 0, output.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, shortcutsPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    public static string BackupPath(string shortcutsPath, int generation) =>
        generation <= 0 ? shortcutsPath + ".bak" : $"{shortcutsPath}.bak.{generation}";

    private static void RotateBackups(string shortcutsPath, byte[] current)
    {
        // Only a readable file is worth keeping: backing up a corrupt one would push good
        // generations out of the rotation.
        try
        {
            if (current.Length > 0)
                _ = VdfBinaryReader.ReadShortcuts(current);
        }
        catch
        {
            return;
        }

        try
        {
            for (int generation = BackupGenerations - 1; generation >= 1; generation--)
            {
                string older = BackupPath(shortcutsPath, generation);
                string newer = BackupPath(shortcutsPath, generation - 1);
                if (File.Exists(newer))
                    File.Move(newer, older, overwrite: true);
            }

            File.WriteAllBytes(BackupPath(shortcutsPath, 0), current);
        }
        catch
        {
            // A failed backup must not block the user's change; the write itself is still atomic.
        }
    }
}
