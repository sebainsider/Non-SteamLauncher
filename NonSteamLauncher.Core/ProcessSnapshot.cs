using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NonSteamLauncher;

public record ProcessInfo(int Id, string ProcessName, int ParentId = 0);

public class ProcessSnapshot
{
    private readonly Dictionary<int, ProcessInfo> _entries;
    private Dictionary<int, string>? _names;

    public ProcessSnapshot(IEnumerable<ProcessInfo> processes)
    {
        _entries = processes.ToDictionary(p => p.Id);
    }

    // Keep the old read-only view for callers that only want names.
    public IReadOnlyDictionary<int, string> Processes =>
        _names ??= _entries.ToDictionary(p => p.Key, p => p.Value.ProcessName);

    internal IReadOnlyDictionary<int, ProcessInfo> Entries => _entries;
    internal long? CapturedAt { get; init; }

    public static ProcessSnapshot Capture()
    {
        if (OperatingSystem.IsWindows()) return CaptureWindows();

        var processes = new List<ProcessInfo>();
        foreach (var proc in Process.GetProcesses())
        {
            using (proc)
            {
                try { processes.Add(new(proc.Id, proc.ProcessName)); }
                catch (InvalidOperationException) { }
            }
        }
        return new(processes);
    }

    // One system snapshot includes both game detection and parent links. No WMI,
    // per-name process enumeration or opening handles on every running application.
    private static ProcessSnapshot CaptureWindows()
    {
        var capturedAt = DateTime.UtcNow.ToFileTimeUtc();
        using var snapshot = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
        if (snapshot.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32FirstW(snapshot, ref entry)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var processes = new List<ProcessInfo>();
        do
        {
            string name = entry.Executable;
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            processes.Add(new(entry.Pid, name, entry.ParentPid));
        } while (Process32NextW(snapshot, ref entry));
        int error = Marshal.GetLastWin32Error();
        if (error != 18 /* ERROR_NO_MORE_FILES */) throw new Win32Exception(error);
        return new(processes) { CapturedAt = capturedAt };
    }

    public List<ProcessInfo> GetNewProcesses(ProcessSnapshot latestSnapshot)
    {
        var result = new List<ProcessInfo>();
        foreach (var item in latestSnapshot._entries.Values)
            if (!_entries.ContainsKey(item.Id)) result.Add(item);
        return result;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        internal uint Size, Usage;
        internal int Pid;
        internal nuint Heap;
        internal uint ModuleId, Threads;
        internal int ParentPid, Priority;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Executable;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
}
