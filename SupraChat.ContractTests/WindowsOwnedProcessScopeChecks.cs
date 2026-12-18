using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SupraChat.Core;

[SupportedOSPlatform("windows")]
internal static class WindowsOwnedProcessScopeChecks
{
    internal static void LaunchDetachedFixtureChild()
    {
        var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var command = new StringBuilder($"\"{shell}\" -NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 40\"");
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        const uint createWithoutWindow = 0x08000000;
        if (!CreateProcess(shell, command, IntPtr.Zero, IntPtr.Zero, false,
                createWithoutWindow, IntPtr.Zero, null, ref startup, out var process))
            throw new Win32Exception();
        using var child = new SafeFileHandle(process.Process, ownsHandle: true);
        using var thread = new SafeFileHandle(process.Thread, ownsHandle: true);
        Console.WriteLine(process.ProcessId);
    }

    internal static async Task RunAsync()
    {
        var scratch = Path.Combine(Path.GetTempPath(), "suprachat-job-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            using var scope = new WindowsOwnedProcessScope();
            var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var pidFile = Path.Combine(scratch, "child.pid");
            var childName = pidFile.Replace("'", "''", StringComparison.Ordinal);
            // Both processes run a fixed local fixture. No user command or profile is used.
            var script = $$"""
                $info = [Diagnostics.ProcessStartInfo]::new()
                $info.FileName = Join-Path $PSHOME 'powershell.exe'
                $info.Arguments = '-NoProfile -NonInteractive -Command "Start-Sleep -Seconds 90"'
                $info.UseShellExecute = $false
                $info.CreateNoWindow = $true
                $child = [Diagnostics.Process]::Start($info)
                try { [IO.File]::WriteAllText('{{childName}}', [string]$child.Id) }
                finally { $child.Dispose() }
                """;
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            StartAndObserveRoot(scope, shell, encoded);
            int childPid = 0;
            await WaitFor(() => File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile), out childPid) && childPid > 0);
            using (var child = Process.GetProcessById(childPid))
            {
                if (child.HasExited) throw new InvalidOperationException("JOB_CHILD_EXITED_BEFORE_STOP");
                // Job accounting can include another process or a still-referenced exit.
                // Verify the exact descendant's membership before acting on the scope.
                if (!scope.ContainsProcess(child.SafeHandle) || scope.ReadActiveProcessCount() == 0)
                    throw new InvalidOperationException("JOB_CHILD_MEMBERSHIP_UNVERIFIED");
                scope.RequestStop();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }
            await WaitFor(() => scope.ReadActiveProcessCount() == 0, "JOB_SCOPE_EMPTY_UNVERIFIED");
            Console.WriteLine("WINDOWS_OWNED_PROCESS_SCOPE_PASS root_exited_before_stop=true descendant_active_before_stop=true scope_empty_after_stop=true");
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static void StartAndObserveRoot(WindowsOwnedProcessScope scope, string shell, string encoded)
    {
        var commandLine = new StringBuilder($"\"{shell}\" -NoProfile -NonInteractive -EncodedCommand {encoded}");
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        const uint createSuspendedWithoutWindow = 0x08000004;
        if (!CreateProcess(shell, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                createSuspendedWithoutWindow, IntPtr.Zero, null, ref startup, out var process))
            throw new Win32Exception();
        using var root = new SafeFileHandle(process.Process, ownsHandle: true);
        using var thread = new SafeFileHandle(process.Thread, ownsHandle: true);
        try { scope.AttachSuspendedRoot(root); }
        catch
        {
            TerminateProcess(root, 1);
            throw;
        }
        if (ResumeThread(thread) != 1) throw new Win32Exception();
        if (WaitForSingleObject(root, 15000) != 0 ||
            !GetExitCodeProcess(root, out uint exitCode) || exitCode != 0)
            throw new InvalidOperationException("JOB_ROOT_EXIT_UNVERIFIED");
    }

    private static async Task WaitFor(Func<bool> ready, string failure = "JOB_CHILD_READY_UNVERIFIED")
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { while (!ready()) await Task.Delay(50, deadline.Token); }
        catch (OperationCanceledException ex) { throw new InvalidOperationException(failure, ex); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
        public ushort ShowWindow, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string? directory,
        ref StartupInfo startup, out ProcessInfo process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle handle, uint timeout);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);
}
