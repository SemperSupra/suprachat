using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace SupraChat;

using SupraChat.Core;

[SupportedOSPlatform("windows")]
internal sealed class WindowsLocalSessionsPipe : IDisposable
{
    private readonly NamedPipeServerStream _pipe;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _serve;
    private int _disposed;

    internal WindowsLocalSessionsPipe(Func<LocalSessionsRequest, CancellationToken, Task<LocalSessionsResponse>> dispatch)
    {
        Endpoint = LocalSessionsControl.Prefix + Guid.NewGuid().ToString("N");
        using var owner = WindowsIdentity.GetCurrent();
        var user = owner.User?.Value ?? throw new UnauthorizedAccessException();
        var logon = GetLogon(owner) ?? throw new UnauthorizedAccessException();
        _pipe = new NamedPipeServerStream(Endpoint, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _serve = ServeAsync(user, logon, dispatch);
    }

    internal string Endpoint { get; }
    internal bool IsListening => !_serve.IsCompleted;

    private async Task ServeAsync(string user, ulong logon,
        Func<LocalSessionsRequest, CancellationToken, Task<LocalSessionsResponse>> dispatch)
    {
        var lifetime = _lifetime.Token;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await _pipe.WaitForConnectionAsync(lifetime).ConfigureAwait(false);
                var retire = false;
                try
                {
                    using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                    requestTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                    var token = requestTimeout.Token;
                    var request = await LocalSessionsControl.ReadAsync<LocalSessionsRequest>(_pipe, token).ConfigureAwait(false);
                    var result = IsSameLogon(user, logon)
                        ? await dispatch(request, token).ConfigureAwait(false)
                        : new LocalSessionsResponse("PEER_REFUSED");
                    retire = result.Status == "SESSION_REVOKED";
                    await LocalSessionsControl.WriteAsync(_pipe, result, token).ConfigureAwait(false);
                    // The client closes after reading the reply. A Windows pipe
                    // disconnect before that can discard the unread reply.
                    await _pipe.ReadAsync(new byte[1], token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or
                                           InvalidDataException or UnauthorizedAccessException or Win32Exception or SecurityException)
                {
                    // This connection failed. No payload or peer token enters diagnostics.
                }
                finally
                {
                    if (retire) Dispose();
                    else if (!lifetime.IsCancellationRequested) _pipe.Disconnect();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // The listener has stopped. A new endpoint needs a new opt-in.
        }
    }

    private bool IsSameLogon(string user, ulong logon)
    {
        var allowed = false;
        _pipe.RunAsClient(() =>
        {
            using var peer = WindowsIdentity.GetCurrent(ifImpersonating: true);
            allowed = peer is not null &&
                peer.ImpersonationLevel is TokenImpersonationLevel.Identification or TokenImpersonationLevel.Impersonation &&
                peer.User?.Value == user && GetLogon(peer) == logon;
        });
        return allowed;
    }

    private static ulong? GetLogon(WindowsIdentity identity) =>
        GetTokenInformation(identity.AccessToken, TokenStatisticsClass, out var statistics,
            Marshal.SizeOf<TokenStatistics>(), out _) ? statistics.AuthenticationId : null;

    private const int TokenStatisticsClass = 10;

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenStatistics
    {
        internal ulong TokenId;
        internal ulong AuthenticationId;
        internal long ExpirationTime;
        internal uint TokenType;
        internal uint ImpersonationLevel;
        internal uint DynamicCharged;
        internal uint DynamicAvailable;
        internal uint GroupCount;
        internal uint PrivilegeCount;
        internal ulong ModifiedId;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        out TokenStatistics statistics, int length, out int returnedLength);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        _pipe.Dispose();
        _ = _serve.ContinueWith(_ => _lifetime.Dispose(), TaskScheduler.Default);
    }
}
