using System.Runtime.InteropServices;

namespace SupraChat.Core;

/// <summary>
/// Owns one public ICoreWebView2Environment reference. Create and dispose on the
/// browser's STA thread, and retain it until all views using ExplicitEnvironment detach.
/// ABI declarations below come from the pinned WebView2 1.0.4258.31 public WebView2.h.
/// </summary>
public sealed class WindowsBrowserEnvironment : IDisposable
{
    private IntPtr _nativePointer;
    private readonly int _ownerThread;
    public IntPtr NativePointer => _nativePointer != IntPtr.Zero ? _nativePointer
        : throw new ObjectDisposedException(nameof(WindowsBrowserEnvironment));
    public bool ExtensionsEnabled { get; }

    private WindowsBrowserEnvironment(IntPtr pointer, bool extensionsEnabled)
    {
        _nativePointer = pointer;
        _ownerThread = Environment.CurrentManagedThreadId;
        ExtensionsEnabled = extensionsEnabled;
    }

    public static async Task<WindowsBrowserEnvironment> CreateAsync(string userDataFolder, bool enableExtensions,
        CancellationToken cancellationToken = default)
    {
        RequireSta();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (string.IsNullOrWhiteSpace(userDataFolder) || !Path.IsPathFullyQualified(userDataFolder) || userDataFolder.Contains('\0'))
            throw new ArgumentException("An absolute application-owned browser data directory is required.", nameof(userDataFolder));
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(userDataFolder);
        var completion = new TaskCompletionSource<WindowsBrowserEnvironment>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new EnvironmentOptions(enableExtensions);
        var callback = new EnvironmentCompleted(completion, enableExtensions);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(TimeSpan.FromSeconds(30));
        using var canceled = bounded.Token.Register(() =>
        {
            if (cancellationToken.IsCancellationRequested) completion.TrySetCanceled(cancellationToken);
            else completion.TrySetException(new TimeoutException("The native browser environment did not complete within 30 seconds."));
        });
        var optionsPointer = Marshal.GetComInterfaceForObject(options, typeof(INativeEnvironmentOptions));
        var callbackPointer = IntPtr.Zero;
        try
        {
            callbackPointer = Marshal.GetComInterfaceForObject(callback, typeof(INativeEnvironmentCompleted));
            var result = Loader.Value(null, userDataFolder, optionsPointer, callbackPointer);
            if (result < 0) completion.TrySetException(Marshal.GetExceptionForHR(result) ?? new COMException("Browser environment creation failed.", result));
            return await completion.Task;
        }
        finally
        {
            if (callbackPointer != IntPtr.Zero) Marshal.Release(callbackPointer);
            Marshal.Release(optionsPointer);
            GC.KeepAlive(callback);
            GC.KeepAlive(options);
        }
    }

    public void Dispose()
    {
        if (_nativePointer == IntPtr.Zero) return;
        if (Environment.CurrentManagedThreadId != _ownerThread)
            throw new InvalidOperationException("Release the browser environment on its owning STA thread after its views detach.");
        Marshal.Release(Interlocked.Exchange(ref _nativePointer, IntPtr.Zero));
    }

    internal static void RequireSta()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The public WebView2 host is available on Windows.");
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("WebView2 operations require the browser's STA thread and active message loop.");
    }

    private static readonly Lazy<CreateEnvironment> Loader = new(() =>
    {
        var architecture = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64", Architecture.Arm64 => "arm64", Architecture.X86 => "x86",
            _ => throw new PlatformNotSupportedException("No packaged WebView2 loader matches this process architecture.")
        };
        var path = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-" + architecture, "native", "WebView2Loader.dll");
        if (!File.Exists(path)) throw new DllNotFoundException("The packaged WebView2 loader is missing. Repair the SupraChat installation.");
        // The process retains this trusted packaged module while native callbacks may exist.
        var library = NativeLibrary.Load(path);
        try { return Marshal.GetDelegateForFunctionPointer<CreateEnvironment>(NativeLibrary.GetExport(library, "CreateCoreWebView2EnvironmentWithOptions")); }
        catch { NativeLibrary.Free(library); throw; }
    });

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int CreateEnvironment([MarshalAs(UnmanagedType.LPWStr)] string? browserExecutableFolder,
        [MarshalAs(UnmanagedType.LPWStr)] string userDataFolder, IntPtr options, IntPtr completed);

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class EnvironmentCompleted(TaskCompletionSource<WindowsBrowserEnvironment> completion,
        bool extensionsEnabled) : INativeEnvironmentCompleted
    {
        public int Invoke(int errorCode, IntPtr environment)
        {
            if (errorCode < 0 || environment == IntPtr.Zero)
                completion.TrySetException(Marshal.GetExceptionForHR(errorCode) ?? new COMException("WebView2 returned no environment.", errorCode));
            else
            {
                Marshal.AddRef(environment);
                var owner = new WindowsBrowserEnvironment(environment, extensionsEnabled);
                if (!completion.TrySetResult(owner)) owner.Dispose();
            }
            return 0;
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class EnvironmentOptions(bool extensionsEnabled) : INativeEnvironmentOptions, INativeEnvironmentOptions6
    {
        private const int ReadOnly = unchecked((int)0x80070005);
        public int get_AdditionalBrowserArguments(out string? value) { value = null; return 0; }
        public int put_AdditionalBrowserArguments(string? value) => ReadOnly;
        public int get_Language(out string? value) { value = null; return 0; }
        public int put_Language(string? value) => ReadOnly;
        public int get_TargetCompatibleBrowserVersion(out string? value) { value = "154.0.4258.31"; return 0; }
        public int put_TargetCompatibleBrowserVersion(string? value) => ReadOnly;
        public int get_AllowSingleSignOnUsingOSPrimaryAccount(out int value) { value = 0; return 0; }
        public int put_AllowSingleSignOnUsingOSPrimaryAccount(int value) => ReadOnly;
        public int get_AreBrowserExtensionsEnabled(out int value) { value = extensionsEnabled ? 1 : 0; return 0; }
        public int put_AreBrowserExtensionsEnabled(int value) => ReadOnly;
    }

    [ComVisible(true), Guid("2fde08a8-1e9a-4766-8c05-95a9ceb9d1c5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface INativeEnvironmentOptions
    {
        [PreserveSig] int get_AdditionalBrowserArguments([MarshalAs(UnmanagedType.LPWStr)] out string? value);
        [PreserveSig] int put_AdditionalBrowserArguments([MarshalAs(UnmanagedType.LPWStr)] string? value);
        [PreserveSig] int get_Language([MarshalAs(UnmanagedType.LPWStr)] out string? value);
        [PreserveSig] int put_Language([MarshalAs(UnmanagedType.LPWStr)] string? value);
        [PreserveSig] int get_TargetCompatibleBrowserVersion([MarshalAs(UnmanagedType.LPWStr)] out string? value);
        [PreserveSig] int put_TargetCompatibleBrowserVersion([MarshalAs(UnmanagedType.LPWStr)] string? value);
        [PreserveSig] int get_AllowSingleSignOnUsingOSPrimaryAccount(out int value);
        [PreserveSig] int put_AllowSingleSignOnUsingOSPrimaryAccount(int value);
    }

    [ComVisible(true), Guid("57d29cc3-c84f-42a0-b0e2-effbd5e179de"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface INativeEnvironmentOptions6
    {
        [PreserveSig] int get_AreBrowserExtensionsEnabled(out int value);
        [PreserveSig] int put_AreBrowserExtensionsEnabled(int value);
    }

    [ComVisible(true), Guid("4e8a3389-c9d8-4bd2-b6b5-124fee6cc14d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface INativeEnvironmentCompleted
    {
        [PreserveSig] int Invoke(int errorCode, IntPtr environment);
    }
}
