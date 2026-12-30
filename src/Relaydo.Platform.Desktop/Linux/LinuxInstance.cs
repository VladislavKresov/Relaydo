using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Relaydo.Platform.Desktop.Linux;

/// One Linux desktop process per user and canonical profile. A connection is
/// the entire activation signal. Never accept paths, commands or URI payloads.
[SupportedOSPlatform("linux")]
public sealed class LinuxInstance : IDisposable
{
    private readonly Socket _listener;
    private readonly uint _uid;
    private readonly object _gate = new();
    private Action? _show;
    private bool _pending;
    private volatile bool _closed;
    private const byte Accepted = 1;

    private LinuxInstance(Socket listener, uint uid)
    {
        _listener = listener;
        _uid = uid;
        _ = ListenAsync();
    }

    // Linux abstract sockets have no filesystem entry to unlink. The kernel
    // releases the binding even after a crash. Hashing also bounds sun_path.
    internal static UnixDomainSocketEndPoint Address(string profileDirectory, uint uid)
    {
        var path = Directory.CreateDirectory(profileDirectory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;
        nint resolved = realpath(path, 0);
        if (resolved == 0) throw new IOException("Unable to resolve the Relaydo profile directory.");
        try
        {
            string canonical = Marshal.PtrToStringUTF8(resolved)!;
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
            return new UnixDomainSocketEndPoint($"\0relaydo.{uid}.{Convert.ToHexString(digest)}");
        }
        finally { free(resolved); }
    }

    // The abstract namespace has no filesystem permissions. Authenticate both
    // ends using the kernel's ucred { pid, uid, gid }, never the channel name.
    internal static bool OwnedBy(Socket peer, uint uid)
    {
        const int SolSocket = 1, SoPeerCred = 17;
        Span<byte> credentials = stackalloc byte[12];
        return peer.GetRawSocketOption(SolSocket, SoPeerCred, credentials) == credentials.Length &&
               BitConverter.ToUInt32(credentials[4..]) == uid;
    }

    /// Returns null only after the existing owner acknowledges activation.
    public static LinuxInstance? Acquire(string profileDirectory)
    {
        uint uid = geteuid();
        var address = Address(profileDirectory, uid);
        var elapsed = Stopwatch.StartNew();
        Span<byte> reply = stackalloc byte[1];
        do
        {
            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                listener.Bind(address);
                listener.Listen(64);
                return new LinuxInstance(listener, uid);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                listener.Dispose();
            }
            catch { listener.Dispose(); throw; }

            try
            {
                using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
                    { SendTimeout = 1000, ReceiveTimeout = 1000 };
                client.Connect(address);
                if (!OwnedBy(client, uid))
                    throw new IOException("The Relaydo activation socket belongs to a different user.");
                if (client.Receive(reply) == 1 && reply[0] == Accepted) return null;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionRefused or
                SocketError.ConnectionReset or SocketError.TimedOut or SocketError.WouldBlock or SocketError.TryAgain)
            {
                // A concurrent owner may still be between Bind and Listen or
                // have exited before acknowledging. Retry the election itself.
            }
            Thread.Sleep(20);
        } while (elapsed.Elapsed < TimeSpan.FromSeconds(3));
        throw new IOException("The running Relaydo instance did not acknowledge activation.");
    }

    public void SetActivationHandler(Action show)
    {
        ArgumentNullException.ThrowIfNull(show);
        bool pending;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _show = show;
            pending = _pending;
            _pending = false;
        }
        if (pending) show();
    }

    private async Task ListenAsync()
    {
        while (!_closed)
        {
            try
            {
                using var peer = await _listener.AcceptAsync().ConfigureAwait(false);
                if (!OwnedBy(peer, _uid)) continue;
                Action? show;
                lock (_gate)
                {
                    if (_closed) return;
                    show = _show;
                    if (show == null) _pending = true;
                }
                show?.Invoke();
                peer.Send([Accepted]);
            }
            catch (Exception) when (_closed) { return; }
            catch (Exception ex)
            {
                // A disconnected launcher or a failed UI dispatch must not
                // permanently disable subsequent activations.
                Trace.TraceWarning("Relaydo activation failed: {0}", ex.Message);
                await Task.Delay(30).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _show = null;
        }
        _listener.Dispose();
    }

    [DllImport("libc")] private static extern uint geteuid();
    [DllImport("libc", SetLastError = true)] private static extern nint realpath(string path, nint resolved);
    [DllImport("libc")] private static extern void free(nint memory);
}
