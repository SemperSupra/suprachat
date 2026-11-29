using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace SupraChat.FullChromeControl;

internal static class NativeFolderPicker
{
    internal static async Task SelectAsync(OwnedProcesses owned, string directory, ControlReceipt receipt, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        IntPtr selectedWindow = IntPtr.Zero;
        while (timer.Elapsed < TimeSpan.FromSeconds(20))
        {
            token.ThrowIfCancellationRequested();
            var processes = owned.Refresh();
            var candidates = new List<IntPtr>();
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out var pid);
                if (!processes.Contains((int)pid) || !IsWindowVisible(window)) return true;
                var name = new StringBuilder(128);
                GetClassName(window, name, name.Capacity);
                if (name.ToString() == "#32770") candidates.Add(window);
                return true;
            }, IntPtr.Zero);
            if (candidates.Count > 1) throw new ControlFailure("NATIVE_FOLDER_DIALOG_AMBIGUOUS");
            if (candidates.Count == 1) { selectedWindow = candidates[0]; break; }
            await Task.Delay(100, token);
        }
        if (selectedWindow == IntPtr.Zero) throw new ControlFailure("NATIVE_FOLDER_DIALOG_UNAVAILABLE");
        receipt.NativeFolderDialogObserved = true;
        var root = AutomationElement.FromHandle(selectedWindow);
        var controls = Descendants(root, token);
        // Standard English IFileOpenDialog folder field only; no arbitrary
        // desktop typing, coordinate fallback, or privileged dialog API.
        var fields = controls.Where(control => control.Current.ControlType == ControlType.Edit &&
            string.Equals(control.Current.Name.TrimEnd(), "Folder:", StringComparison.OrdinalIgnoreCase) &&
            control.Current.IsEnabled && !control.Current.IsOffscreen && control.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) &&
            pattern is ValuePattern { Current.IsReadOnly: false }).ToArray();
        if (fields.Length != 1) throw new ControlFailure("NATIVE_FOLDER_FIELD_UNAVAILABLE");
        var buttons = controls.Where(control => control.Current.ControlType == ControlType.Button &&
            string.Equals(control.Current.Name, "Select Folder", StringComparison.OrdinalIgnoreCase) &&
            control.Current.IsEnabled && !control.Current.IsOffscreen && control.TryGetCurrentPattern(InvokePattern.Pattern, out _)).ToArray();
        if (buttons.Length != 1) throw new ControlFailure("NATIVE_SELECT_FOLDER_CONTROL_UNAVAILABLE");
        receipt.NativeFolderFieldObserved = true;
        ((ValuePattern)fields[0].GetCurrentPattern(ValuePattern.Pattern)).SetValue(directory);
        if (!string.Equals(((ValuePattern)fields[0].GetCurrentPattern(ValuePattern.Pattern)).Current.Value,
                directory, StringComparison.OrdinalIgnoreCase)) throw new ControlFailure("NATIVE_FOLDER_VALUE_UNCONFIRMED");
        ((InvokePattern)buttons[0].GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        timer.Restart();
        while (IsWindow(selectedWindow))
        {
            token.ThrowIfCancellationRequested();
            if (timer.Elapsed > TimeSpan.FromSeconds(10)) throw new ControlFailure("NATIVE_FOLDER_SELECTION_UNCONFIRMED");
            await Task.Delay(100, token);
        }
        receipt.NativeFolderSelected = true;
    }

    private static List<AutomationElement> Descendants(AutomationElement root, CancellationToken token)
    {
        var result = new List<AutomationElement>();
        var queue = new Queue<(AutomationElement Element, int Depth)>();
        queue.Enqueue((root, 0));
        var walker = TreeWalker.ControlViewWalker;
        while (queue.TryDequeue(out var next))
        {
            token.ThrowIfCancellationRequested();
            if (result.Count >= 256 || next.Depth > 12) throw new ControlFailure("NATIVE_DIALOG_TREE_LIMIT");
            result.Add(next.Element);
            for (var child = walker.GetFirstChild(next.Element); child is not null; child = walker.GetNextSibling(child))
            {
                if (queue.Count + result.Count >= 256) throw new ControlFailure("NATIVE_DIALOG_TREE_LIMIT");
                queue.Enqueue((child, next.Depth + 1));
            }
        }
        return result;
    }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int count);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(IntPtr window);
}
