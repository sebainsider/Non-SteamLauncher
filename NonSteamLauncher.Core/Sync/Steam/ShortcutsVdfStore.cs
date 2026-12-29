namespace NonSteamLauncher.Sync.Steam;

public sealed class ShortcutRevisionConflictException() : IOException(
    "Steam shortcuts changed while editing. Refresh the library and try again.");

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

    /// <summary>Only an absent file can start an empty library. Keep the exact bytes for Save.</summary>
    public static bool TryLoad(string shortcutsPath, out List<SteamShortcut> shortcuts, out string? error) =>
        TryLoad(shortcutsPath, out shortcuts, out error, out _);

    public static bool TryLoad(string shortcutsPath, out List<SteamShortcut> shortcuts, out string? error,
        out byte[]? original)
    {
        shortcuts = [];
        original = null;
        error = null;
        try
        {
            original = File.ReadAllBytes(shortcutsPath);
            shortcuts = ReadComplete(original);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// The expected revision is the raw file read before editing, or null for creation.
    /// A stale edit must never replace a newer library, even when both files parse.
    /// </summary>
    public static void Save(string shortcutsPath, List<SteamShortcut> shortcuts, byte[]? expected,
        Action? validateProfile = null)
    {
        ArgumentNullException.ThrowIfNull(shortcuts);
        var output = VdfBinaryWriter.WriteShortcuts(shortcuts);
        var roundTrip = ReadComplete(output);
        if (roundTrip.Count != shortcuts.Count || !VdfBinaryWriter.WriteShortcuts(roundTrip).AsSpan().SequenceEqual(output))
            throw new InvalidDataException("Refusing to write shortcuts.vdf: the edited library did not round-trip.");
        if (expected is not null) ReadComplete(expected);

        var directory = Path.GetDirectoryName(shortcutsPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        string unique = shortcutsPath + "." + Guid.NewGuid().ToString("N");
        string temp = unique + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(output);
                stream.Flush(flushToDisk: true);
            }

            if (!Matches(temp, output)) throw new IOException("Could not verify the temporary shortcuts file.");
            // Serialize cooperating writers across processes. Steam itself can still
            // replace the file, so capture the exact displaced version atomically.
            using var writer = AcquireWriter(shortcutsPath);
            validateProfile?.Invoke();
            if (expected is null)
            {
                try { File.Move(temp, shortcutsPath, overwrite: false); }
                catch (IOException) when (File.Exists(shortcutsPath)) { throw new ShortcutRevisionConflictException(); }
            }
            else
            {
                if (!Matches(shortcutsPath, expected)) throw new ShortcutRevisionConflictException();
                if (output.AsSpan().SequenceEqual(expected)) return;

                var displaced = unique + ".previous";
                try { File.Replace(temp, shortcutsPath, displaced); }
                catch (FileNotFoundException) { throw new ShortcutRevisionConflictException(); }
                if (!Matches(displaced, expected))
                {
                    // Steam won the final race. Restore its file only while our output
                    // is still current. Preserve any additional editor's bytes for recovery.
                    if (Matches(shortcutsPath, output))
                    {
                        var recovery = unique + ".recovery";
                        File.Replace(displaced, shortcutsPath, recovery);
                        if (Matches(recovery, output)) File.Delete(recovery);
                    }
                    throw new ShortcutRevisionConflictException();
                }

                RotateBackups(shortcutsPath, displaced);
            }

            if (!Matches(shortcutsPath, output)) throw new ShortcutRevisionConflictException();
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    private static FileStream AcquireWriter(string path)
    {
        try
        {
            return new FileStream(path + ".bpp-write-lock", FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 80 or 183 or 17)
        {
            throw new ShortcutRevisionConflictException();
        }
    }

    private static bool Matches(string path, byte[] expected)
    {
        try { return File.ReadAllBytes(path).AsSpan().SequenceEqual(expected); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    public static string BackupPath(string shortcutsPath, int generation) =>
        generation <= 0 ? shortcutsPath + ".bak" : $"{shortcutsPath}.bak.{generation}";

    private static void RotateBackups(string shortcutsPath, string displaced)
    {
        try
        {
            for (int generation = BackupGenerations - 1; generation >= 1; generation--)
            {
                string older = BackupPath(shortcutsPath, generation);
                string newer = BackupPath(shortcutsPath, generation - 1);
                if (File.Exists(newer))
                    File.Move(newer, older, overwrite: true);
            }

            File.Move(displaced, BackupPath(shortcutsPath, 0), overwrite: true);
        }
        catch
        {
            // Keep the unique .previous file if the usual backup name is locked.
        }
    }
}
