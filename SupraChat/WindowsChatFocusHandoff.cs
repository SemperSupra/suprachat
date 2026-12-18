using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace SupraChat;

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
internal sealed class WindowsChatFocusHandoff : ICoreWebView2MoveFocusRequestedEventHandler, IDisposable
{
    private readonly Func<bool, bool> _focusTerminal;
    private ICoreWebView2Controller? _controller;
    private EventRegistrationToken _registration;

    private WindowsChatFocusHandoff(IWindowsWebView2PlatformHandle adapter, ICoreWebView2Controller controller,
        Func<bool, bool> focusTerminal)
    {
        Adapter = adapter;
        _controller = controller;
        _focusTerminal = focusTerminal;
    }

    internal IWindowsWebView2PlatformHandle Adapter { get; }

    internal static WindowsChatFocusHandoff? TryAttach(IWindowsWebView2PlatformHandle adapter,
        Func<bool, bool> focusTerminal)
    {
        if (!OperatingSystem.IsWindows()) return null;
        IntPtr pointer = IntPtr.Zero;
        try
        {
            pointer = adapter.CoreWebView2Controller;
            if (pointer == IntPtr.Zero ||
                Marshal.GetObjectForIUnknown(pointer) is not ICoreWebView2Controller controller)
                return null;

            var handoff = new WindowsChatFocusHandoff(adapter, controller, focusTerminal);
            return controller.add_MoveFocusRequested(handoff, out handoff._registration) >= 0 ? handoff : null;
        }
        catch (COMException)
        {
            // Keep the adapter's default focus behavior if subscription is unavailable.
            return null;
        }
        finally
        {
            // Avalonia's COM marshaller gives us one owned pointer reference.
            if (pointer != IntPtr.Zero) Marshal.Release(pointer);
        }
    }

    void ICoreWebView2MoveFocusRequestedEventHandler.Invoke(ICoreWebView2Controller sender,
        ICoreWebView2MoveFocusRequestedEventArgs args)
    {
        if (_controller is null) return;
        try
        {
            if (args.GetHandled(out var handled) < 0 || handled != 0 ||
                args.GetReason(out var reason) < 0) return;
            if (reason is not (MoveFocusReason.Next or MoveFocusReason.Previous)) return;

            if (_focusTerminal(reason == MoveFocusReason.Previous)) args.SetHandled(1);
        }
        catch (COMException)
        {
            // A disconnected controller cannot complete this handoff.
        }
    }

    public void Dispose()
    {
        if (_controller is not { } controller) return;
        _controller = null;
        try { controller.remove_MoveFocusRequested(_registration); }
        catch (COMException) { }
    }

    internal static bool IsActiveHost(IntPtr window) =>
        OperatingSystem.IsWindows() && window != IntPtr.Zero && GetForegroundWindow() == window;

    internal static bool TryFocusHost(IntPtr window)
    {
        if (!IsActiveHost(window)) return false;
        if (GetFocus() != window) SetFocus(window);
        return GetFocus() == window;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SetFocus(IntPtr window);
}

// The .NET SDK doesn't expose a controller factory for an existing COM pointer.
// Declare the published IUnknown interfaces through the last vtable entry we use.
[ComImport]
[Guid("4D00C0D1-9434-4EB6-8078-8697A560334F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICoreWebView2Controller
{
    int GetIsVisible();
    void SetIsVisible(int value);
    WebViewBounds GetBounds();
    void SetBounds(WebViewBounds value);
    double GetZoomFactor();
    void SetZoomFactor(double value);
    void add_ZoomFactorChanged(IntPtr handler, out EventRegistrationToken token);
    void remove_ZoomFactorChanged(EventRegistrationToken token);
    void SetBoundsAndZoomFactor(WebViewBounds bounds, double zoomFactor);
    void MoveFocus(MoveFocusReason reason);
    [PreserveSig]
    int add_MoveFocusRequested(ICoreWebView2MoveFocusRequestedEventHandler handler, out EventRegistrationToken token);
    [PreserveSig]
    int remove_MoveFocusRequested(EventRegistrationToken token);
}

[ComImport]
[Guid("69035451-6DC7-4CB8-9BCE-B2BD70AD289F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICoreWebView2MoveFocusRequestedEventHandler
{
    void Invoke(ICoreWebView2Controller sender, ICoreWebView2MoveFocusRequestedEventArgs args);
}

[ComImport]
[Guid("2D6AA13B-3839-4A15-92FC-D88B3C0D9C9D")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICoreWebView2MoveFocusRequestedEventArgs
{
    [PreserveSig]
    int GetReason(out MoveFocusReason reason);
    [PreserveSig]
    int GetHandled(out int handled);
    [PreserveSig]
    int SetHandled(int handled);
}

internal enum MoveFocusReason
{
    Programmatic,
    Next,
    Previous
}

[StructLayout(LayoutKind.Sequential)]
internal struct WebViewBounds
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}

[StructLayout(LayoutKind.Sequential)]
internal struct EventRegistrationToken
{
    public long Value;
}
