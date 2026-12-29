using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("NonSteamLauncher.Tests")]

namespace NonSteamLauncher;

// Creation time is the Windows FILETIME, taken from the same handle as the image path.
public sealed record ProcessIdentity(int Id, int SessionId, long Created, string ImagePath)
{
    public string Name => Path.GetFileNameWithoutExtension(ImagePath);
}

public enum LaunchProcessAction { Minimize, CloseLauncher, DisableOverlay }

internal static class NativeProcess
{
    private const uint Query = 0x1000, Terminate = 1;

    internal static ProcessIdentity? Inspect(int pid)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var handle = OpenProcess(Query, false, pid);
        return Read(handle, pid);
    }

    private static ProcessIdentity? Read(SafeProcessHandle handle, int pid)
    {
        if (handle.IsInvalid || !ProcessIdToSessionId(pid, out int session) || session == 0 ||
            !GetProcessTimes(handle, out var created, out var exited, out _, out _) || exited != 0)
            return null;
        var path = new StringBuilder(1024);
        int length = path.Capacity;
        return QueryFullProcessImageNameW(handle, 0, path, ref length)
            ? new(pid, session, created, path.ToString()) : null;
    }

    internal static bool Apply(ProcessIdentity expected, LaunchProcessAction action, Action<int> minimize)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var rights = action == LaunchProcessAction.Minimize ? Query : Query | Terminate;
        using var handle = OpenProcess(rights, false, expected.Id);
        // Do not reopen the PID after checking it. No tree kill: children may be
        // installers, services or another game launched from the same client.
        if (Read(handle, expected.Id) != expected) return false;
        if (action != LaunchProcessAction.Minimize) return TerminateProcess(handle, 1);
        minimize(expected.Id);
        return true;
    }

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    internal static extern bool ProcessIdToSessionId(int pid, out int session);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder fileName, ref int size);
    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
}

/// <summary>Only the launch root and its observed descendants can authorize window or process changes.</summary>
internal sealed class LaunchProcesses
{
    private static readonly HashSet<string> Clients = new(StringComparer.OrdinalIgnoreCase)
    {
        "EpicGamesLauncher", "EADesktop", "EALauncher", "Origin", "UbisoftConnect", "upc",
        "Uplay", "UbisoftGameLauncher", "UbisoftGameLauncher64", "Battle.net", "GalaxyClient",
        "XboxPcApp", "XboxApp"
    };
    private static readonly HashSet<string> Helpers = new(StringComparer.OrdinalIgnoreCase)
    {
        "EpicWebHelper", "EACefSubProcess", "EAWebKit", "UplayWebCore", "GalaxyClient Helper",
        "GOG Galaxy Notifications Renderer", "GalaxyOverlay"
    };
    private static readonly HashSet<string> Bridges = new(StringComparer.OrdinalIgnoreCase)
    {
        "EpicGamesLauncherUpdate", "EpicGamesLauncherMigrate", "EpicGamesLauncherSetup", "EpicInstaller",
        "EALink", "Link2EA", "EASteamProxy"
    };
    private static readonly HashSet<string> Overlays = new(StringComparer.OrdinalIgnoreCase)
    {
        "EOSOverlayRenderer", "EOSOverlayRenderer-Win64-Shipping", "EOSOverlayRenderer-Win32-Shipping"
    };

    internal static bool IsClient(string name) => Clients.Contains(name);

    private readonly IProcessProvider _provider;
    private readonly ProcessSnapshot _before;
    private readonly ProcessIdentity? _root;
    internal IReadOnlySet<string> Store { get; }
    private readonly bool _disableOverlay;
    private readonly Dictionary<int, ProcessIdentity> _owned = [];
    private readonly List<ProcessIdentity> _launchers = [];

    internal LaunchProcesses(IProcessProvider provider, ProcessSnapshot before, Options options)
    {
        _provider = provider;
        _before = before;
        Store = DefaultProcessProvider.GetLauncherProcessNames(options.LaunchCommand).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _disableOverlay = options.DisableOverlay;
        var root = provider.LaunchedProcess;
        if (root == null || root.SessionId <= 0 || root.SessionId != provider.SessionId ||
            root.Created <= 0 || root.Created < before.CapturedAt || before.Entries.ContainsKey(root.Id) || !Path.IsPathFullyQualified(root.ImagePath)) return;
        var command = options.LaunchCommand.Trim('"', '\'');
        if (command.Contains("://", StringComparison.Ordinal)
            ? Store.Contains(root.Name) && (IsClient(root.Name) || Bridges.Contains(root.Name))
            : root.ImagePath.Equals(command, StringComparison.OrdinalIgnoreCase))
            _root = root;
    }

    internal bool HasLauncher => _launchers.Any(p => IsClient(p.Name));

    internal List<ProcessInfo> Observe(ProcessSnapshot snapshot)
    {
        var added = _before.GetNewProcesses(snapshot);
        if (_root == null) return added;
        var checkedThisTick = new Dictionary<int, ProcessIdentity?>();
        _launchers.Clear();

        ProcessIdentity? Trace(ProcessInfo item)
        {
            if (checkedThisTick.TryGetValue(item.Id, out var known)) return known;
            if (_before.Entries.ContainsKey(item.Id)) return null;
            checkedThisTick[item.Id] = null; // Reject parent cycles and repeated failed lookups.
            var identity = _provider.Identify(item.Id);
            if (identity == null || identity.Id != item.Id || identity.SessionId != _root.SessionId ||
                identity.Created < _root.Created || identity.Created > snapshot.CapturedAt ||
                !Path.IsPathFullyQualified(identity.ImagePath) ||
                !identity.ImagePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                !item.ProcessName.Equals(identity.Name, StringComparison.OrdinalIgnoreCase)) return null;

            // Once observed, a child may outlive its launcher. A recycled PID has a different identity.
            if (_owned.TryGetValue(item.Id, out var previous) && previous != identity) return null;
            if (identity != _root && previous == null)
            {
                if (item.Id == _root.Id || !snapshot.Entries.TryGetValue(item.ParentId, out var parent) ||
                    Trace(parent) is not { } ancestor || ancestor.Created > identity.Created) return null;
            }

            _owned.TryAdd(item.Id, identity);
            checkedThisTick[item.Id] = identity;
            return identity;
        }

        foreach (var item in added)
        {
            var name = item.ProcessName;
            var overlay = _disableOverlay && Overlays.Contains(name);
            // Protocol handlers and self-updaters can prove lineage but are never action targets.
            if (!overlay && !(Store.Contains(name) && (IsClient(name) || Helpers.Contains(name) || Bridges.Contains(name)))) continue;
            if (Trace(item) is not { } verified) continue;
            if (overlay) _provider.ApplyToProcess(verified, LaunchProcessAction.DisableOverlay);
            else if (!Bridges.Contains(name)) _launchers.Add(verified);
        }
        return added;
    }

    internal void Minimize()
    {
        foreach (var item in _launchers)
            if (IsClient(item.Name)) _provider.ApplyToProcess(item, LaunchProcessAction.Minimize);
    }

    internal void Close()
    {
        foreach (var item in _launchers)
            _provider.ApplyToProcess(item, LaunchProcessAction.CloseLauncher);
    }
}
