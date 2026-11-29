using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SupraChat.FullChromeControl;

/// <summary>Only the started driver and its observed descendants. Never search
/// by a user's browser/profile, and fence PID reuse with process start times.</summary>
internal sealed class OwnedProcesses
{
    private readonly Dictionary<int, DateTime> _known = new();
    private readonly int _driver;
    private readonly object _gate = new();
    internal bool BrowserSeen { get; private set; }
    internal bool ForcedCleanupUsed { get; private set; }

    internal OwnedProcesses(int driver)
    {
        _driver = driver;
        using var process = Process.GetProcessById(driver);
        _known.Add(driver, process.StartTime.ToUniversalTime());
    }

    internal HashSet<int> Refresh()
    {
        lock (_gate)
        {
            var alive = _known.Where(pair => Alive(pair.Key, pair.Value)).Select(pair => pair.Key).ToHashSet();
            var snapshot = CreateToolhelp32Snapshot(2, 0);
            if (snapshot == new IntPtr(-1)) throw new ControlFailure("PROCESS_OWNERSHIP_UNAVAILABLE");
            try
            {
                var entries = new List<(int Pid, int Parent)>();
                var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
                if (!Process32First(snapshot, ref entry)) throw new ControlFailure("PROCESS_ENUMERATION_UNAVAILABLE");
                do
                {
                    if (entries.Count >= 4096) throw new ControlFailure("PROCESS_SNAPSHOT_LIMIT");
                    entries.Add(((int)entry.ProcessId, (int)entry.ParentProcessId));
                } while (Process32Next(snapshot, ref entry));
                if (Marshal.GetLastWin32Error() != 18) // ERROR_NO_MORE_FILES
                    throw new ControlFailure("PROCESS_ENUMERATION_INCOMPLETE");
                // Browser children can spawn while the driver is starting. Use
                // only descendants of a still-live, previously observed owner.
                for (var round = 0; round < 12; round++)
                {
                    var added = false;
                    foreach (var candidate in entries)
                        if (!alive.Contains(candidate.Pid) && alive.Contains(candidate.Parent))
                        {
                            try
                            {
                                using var process = Process.GetProcessById(candidate.Pid);
                                var started = process.StartTime.ToUniversalTime();
                                if (started < _known[candidate.Parent]) continue;
                                if (_known.Count >= 128) throw new ControlFailure("OWNED_PROCESS_LIMIT");
                                _known[candidate.Pid] = started;
                                alive.Add(candidate.Pid);
                                BrowserSeen |= candidate.Pid != _driver && process.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase);
                                added = true;
                            }
                            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                            {
                                if (!Retired(candidate.Pid)) throw new ControlFailure("DESCENDANT_IDENTITY_UNAVAILABLE");
                            }
                        }
                    if (!added) break;
                }
                return alive;
            }
            finally { CloseHandle(snapshot); }
        }
    }

    internal bool DriverExited { get { lock (_gate) return !Alive(_driver, _known[_driver]); } }
    internal bool DescendantsExited { get { lock (_gate) return _known.All(pair => pair.Key == _driver || !Alive(pair.Key, pair.Value)); } }

    internal async Task<bool> StopRemainingAsync()
    {
        var graceful = Stopwatch.StartNew();
        while (graceful.Elapsed < TimeSpan.FromSeconds(5))
        {
            Refresh();
            if (DriverExited && DescendantsExited) return false;
            await Task.Delay(100);
        }
        KeyValuePair<int, DateTime>[] remaining;
        lock (_gate) remaining = _known.OrderBy(pair => pair.Key == _driver ? 1 : 0).ToArray();
        foreach (var pair in remaining)
        {
            if (!Alive(pair.Key, pair.Value)) continue;
            try
            {
                using var process = Process.GetProcessById(pair.Key);
                // Retain a handle before the identity check, so Kill addresses
                // this process object even if its PID is recycled concurrently.
                _ = process.SafeHandle;
                if (process.StartTime.ToUniversalTime() != pair.Value) continue;
                ForcedCleanupUsed = true;
                process.Kill();
            }
            catch (Exception error) when ((error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) &&
                                         !Alive(pair.Key, pair.Value)) { }
        }
        var end = Stopwatch.StartNew();
        while (!DriverExited || !DescendantsExited)
        {
            if (end.Elapsed > TimeSpan.FromSeconds(10)) throw new ControlFailure("OWNED_PROCESS_EXIT_UNCONFIRMED");
            await Task.Delay(100);
        }
        return ForcedCleanupUsed;
    }

    private static bool Retired(int id)
    {
        try { using var process = Process.GetProcessById(id); return process.HasExited; }
        catch (ArgumentException) { return true; }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    private static bool Alive(int id, DateTime started)
    {
        try { using var p = Process.GetProcessById(id); return p.StartTime.ToUniversalTime() == started && !p.HasExited; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public UIntPtr DefaultHeap;
        public uint ModuleId, Threads, ParentProcessId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32First(IntPtr handle, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32Next(IntPtr handle, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
}
