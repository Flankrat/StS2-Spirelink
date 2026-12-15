using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace STS2Mobile.Steam.Multiplayer;

// The native P2P transport: Valve's open-source GameNetworkingSockets behind the small C wrapper
// in native/steam-p2p/source/sts2_gns.cpp (from JesseChagas/StS2-Mobile). All Steam C++ objects
// and the private key stay in native code; C# only passes bytes and reads states.
//
// One transport at a time (the wrapper has a single global context).
internal sealed class NativeGns : IDisposable
{
    private const string Library = "sts2_gns";
    internal const int RequiredAbi = 4;
    internal const int RequiredRevision = 8; // 8: relay settings and route

    // Route of the joined connection (sts_gns_route).
    internal const int RouteNone = 0;
    internal const int RouteDirect = 1;
    internal const int RouteRelay = 2;

    // Connection states (ESteamNetworkingConnectionState).
    internal const int StateConnected = 3;
    internal const int StateClosedByPeer = 4;
    internal const int StateProblemDetectedLocally = 5;

    // Send flags used by the game's own Steam transport (k_nSteamNetworkingSend_*).
    internal const int SendUnreliable = 0;
    internal const int SendReliable = 8;

    private static readonly object Gate = new();
    private static bool _active;
    private bool _owns;
    private readonly byte[] _signalBuffer = new byte[131072];
    private readonly byte[] _receiveBuffer = new byte[1048576];
    private readonly byte[] _eventBuffer = new byte[512];

    // Absolute path from Android (ApplicationInfo.nativeLibraryDir), set before first use.
    internal static string LibraryPath { get; set; } = "";

    static NativeGns() => NativeLibrary.SetDllImportResolver(typeof(NativeGns).Assembly, Resolve);

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Library)
            return IntPtr.Zero;
        if (!string.IsNullOrEmpty(LibraryPath))
            return NativeLibrary.Load(LibraryPath);
        return NativeLibrary.TryLoad("libsts2_gns.so", out var handle) ? handle : IntPtr.Zero;
    }

    // Fails early, with a plain message, if the APK carries an old or wrong library.
    internal static void CheckAvailability()
    {
        if (sts_gns_abi_version() != RequiredAbi || TransportRevision < RequiredRevision)
            throw new InvalidOperationException("The app's Steam networking library does not match this version. Reinstall the app.");
    }

    internal static int TransportRevision
    {
        get
        {
            try { return sts_gns_transport_revision(); }
            catch (EntryPointNotFoundException) { return 0; }
        }
    }

    internal NativeGns(ulong self, uint appId)
    {
        lock (Gate)
        {
            if (_active)
                throw new InvalidOperationException("Another Steam connection is still closing. Try again in a moment.");
            CheckAvailability();
            var error = new byte[1024];
            Require(sts_gns_init(self, appId, error, error.Length), error);
            _active = _owns = true;
        }
    }

    // The setup calls below also go through Gate and refuse once the context is closed (same
    // reason as the connection calls further down). A session closed while it was still
    // connecting (for example during the certificate request) frees the context; without this,
    // InstallCertificate and the others then wrote into freed memory.
    internal int LocalAddressCount()
    {
        lock (Gate)
            return _owns ? sts_gns_local_address_count() : 0;
    }

    internal byte[] PublicKey()
    {
        var key = new byte[32];
        var error = new byte[1024];
        lock (Gate)
        {
            RequireOpen();
            Require(sts_gns_public_key(key, key.Length, error, error.Length), error);
        }
        return key;
    }

    // Valve certificate authorities, from Steam's public networking config.
    internal void AddAuthority(string certificate)
    {
        var error = new byte[1024];
        lock (Gate)
        {
            RequireOpen();
            Require(sts_gns_add_ca(certificate, error, error.Length), error);
        }
    }

    internal void RevokeAuthority(ulong keyId)
    {
        lock (Gate)
            if (_owns)
                sts_gns_revoke_ca(keyId);
    }

    // The certificate Steam signed for this session's public key.
    internal void InstallCertificate(byte[] certificate, ulong authority, byte[] signature)
    {
        var error = new byte[1024];
        lock (Gate)
        {
            RequireOpen();
            Require(sts_gns_install_cert(certificate, certificate.Length, authority, signature, signature.Length, error, error.Length), error);
        }
    }

    // TURN servers for connections started after this call; relayOnly drops the direct routes.
    internal void SetRelay(RelaySettings relay)
    {
        var error = new byte[1024];
        lock (Gate)
        {
            RequireOpen();
            Require(sts_gns_set_relay(relay?.Servers ?? "", relay?.Usernames ?? "", relay?.Passwords ?? "",
                relay?.RelayOnly == true ? 1 : 0, error, error.Length), error);
        }
    }

    // Caller holds Gate.
    private void RequireOpen()
    {
        if (!_owns)
            throw new InvalidOperationException("The connection is closed.");
    }

    // The connection calls below all go through Gate, and do nothing once the context is closed.
    // Why: the C wrapper only locks its signal/event queues; its connection fields (conn, the
    // pending message) are also changed by Valve's callbacks during sts_gns_pump, and
    // sts_gns_close frees the whole context. The game thread, the background pump and the close
    // can call in from different threads, so they are serialised here instead (this class is the
    // wrapper's only caller), which also protects the shared buffers below. Uncontended locks
    // cost well under a microsecond.

    // Whether the live connection is direct or through the relay (RouteNone until connected).
    internal int Route()
    {
        lock (Gate)
            return _owns ? sts_gns_route() : RouteNone;
    }

    internal void Connect(ulong peer)
    {
        var error = new byte[1024];
        lock (Gate)
        {
            if (!_owns || sts_gns_connect(peer, error, error.Length) == 0)
                throw new InvalidOperationException(_owns ? Text(error) : "The connection is closed.");
        }
    }

    internal void Pump()
    {
        lock (Gate)
            if (_owns)
                sts_gns_pump();
    }

    // Signals carry ICE candidates and handshakes between the two peers, through Steam.
    internal bool InputSignal(byte[] bytes)
    {
        lock (Gate)
            return _owns && sts_gns_input_signal(bytes, bytes.Length) != 0;
    }

    internal (ulong Peer, byte[] Bytes)? PollSignal()
    {
        lock (Gate)
        {
            if (!_owns)
                return null;
            var size = sts_gns_poll_signal(out var peer, _signalBuffer, _signalBuffer.Length);
            if (size < 0)
                throw new InvalidDataException("A native signal was larger than allowed.");
            return size == 0 ? null : (peer, _signalBuffer[..size]);
        }
    }

    internal (int State, int Reason, string Detail)? PollEvent()
    {
        lock (Gate)
        {
            if (!_owns)
                return null;
            var available = sts_gns_poll_event(out var state, out var reason, _eventBuffer, _eventBuffer.Length);
            return available == 0 ? null : (state, reason, Text(_eventBuffer));
        }
    }

    internal (byte[] Bytes, int Flags, int Channel)? Receive()
    {
        lock (Gate)
        {
            if (!_owns)
                throw new IOException("The connection is closed.");
            var size = sts_gns_receive(_receiveBuffer, _receiveBuffer.Length, out var flags, out var channel);
            if (size == -1)
                throw new IOException("The connection cannot receive messages.");
            if (size < 0)
                throw new InvalidDataException("A game message was larger than allowed.");
            return size == 0 ? null : (_receiveBuffer[..size], flags, channel);
        }
    }

    internal void Send(byte[] bytes, int flags)
    {
        lock (Gate)
        {
            if (!_owns)
                throw new IOException("The connection is closed.");
            var result = sts_gns_send(bytes, bytes.Length, flags);
            if (result != 1)
                throw new IOException("Sending to the host failed (" + result + ").");
        }
    }

    // ---- Hosting (the phone accepts friends' connections) ----
    // The wrapper keeps one connection per remote player. A friend's connection is only
    // accepted after HostAllow names them (they joined the lobby), and never past maxPeers.

    // Opens the P2P listen socket for 1-3 remote players. Needs the installed certificate.
    internal void Listen(int maxPeers)
    {
        var error = new byte[1024];
        lock (Gate)
        {
            RequireOpen();
            Require(sts_gns_host_listen(maxPeers, error, error.Length), error);
        }
    }

    // Lets a lobby member's connection request through (or stops letting it through).
    internal void HostAllow(ulong peer, bool allow)
    {
        lock (Gate)
            if (_owns)
                sts_gns_host_allow(peer, allow ? 1 : 0);
    }

    // While closed, new connection requests are refused; connected players stay.
    internal void HostSetClosed(bool closed)
    {
        lock (Gate)
            if (_owns)
                sts_gns_host_set_closed(closed ? 1 : 0);
    }

    // A signal from a friend. The wrapper checks that it really comes from that friend.
    internal bool HostInputSignal(ulong sender, byte[] bytes)
    {
        lock (Gate)
            return _owns && sts_gns_host_input(sender, bytes, bytes.Length) != 0;
    }

    internal (ulong Peer, int State, int Reason, string Detail)? HostPollEvent()
    {
        lock (Gate)
        {
            if (!_owns)
                return null;
            var available = sts_gns_host_poll_event(out var peer, out var state, out var reason, _eventBuffer, _eventBuffer.Length);
            return available == 0 ? null : (peer, state, reason, Text(_eventBuffer));
        }
    }

    // Next message from any player, taken from each connection in turn.
    internal (ulong Peer, byte[] Bytes, int Flags, int Channel)? HostReceive()
    {
        lock (Gate)
        {
            if (!_owns)
                throw new IOException("The host is closed.");
            var size = sts_gns_host_receive(out var peer, _receiveBuffer, _receiveBuffer.Length, out var flags, out var channel);
            if (size < 0)
                throw new InvalidDataException("A game message was larger than allowed.");
            return size == 0 ? null : (peer, _receiveBuffer[..size], flags, channel);
        }
    }

    // False when that player is no longer connected (the game then drops them itself).
    internal bool HostSend(ulong peer, byte[] bytes, int flags)
    {
        lock (Gate)
            return _owns && sts_gns_host_send(peer, bytes, bytes.Length, flags) == 1;
    }

    internal void HostClosePeer(ulong peer, int reason, string detail, bool linger)
    {
        lock (Gate)
            if (_owns)
                sts_gns_host_close_peer(peer, reason, detail ?? "", linger ? 1 : 0);
    }

    // Starts closing but keeps the context, so close/ack signals can still be forwarded.
    internal bool BeginClose()
    {
        lock (Gate)
            return _owns && sts_gns_begin_close() != 0;
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (!_owns)
                return;
            sts_gns_close();
            _owns = _active = false;
        }
    }

    private static string Text(byte[] buffer)
    {
        var end = Array.IndexOf(buffer, (byte)0);
        return Encoding.UTF8.GetString(buffer, 0, end < 0 ? buffer.Length : end);
    }

    private static void Require(int success, byte[] error)
    {
        if (success <= 0)
            throw new InvalidOperationException(Text(error));
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_abi_version();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_transport_revision();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_local_address_count();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_init(ulong self, uint app, [Out] byte[] error, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_public_key([Out] byte[] key, int size, [Out] byte[] error, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_add_ca([MarshalAs(UnmanagedType.LPUTF8Str)] string certificate, [Out] byte[] error, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void sts_gns_revoke_ca(ulong id);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_install_cert(byte[] cert, int length, ulong authority, byte[] signature, int signatureLength, [Out] byte[] error, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_set_relay([MarshalAs(UnmanagedType.LPUTF8Str)] string servers, [MarshalAs(UnmanagedType.LPUTF8Str)] string users, [MarshalAs(UnmanagedType.LPUTF8Str)] string passes, int relayOnly, [Out] byte[] error, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_route();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern uint sts_gns_connect(ulong peer, [Out] byte[] error, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_input_signal(byte[] bytes, int size);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void sts_gns_pump();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_poll_signal(out ulong peer, [Out] byte[] bytes, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_poll_event(out int state, out int reason, [Out] byte[] detail, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_receive([Out] byte[] bytes, int capacity, out int flags, out int channel);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_send(byte[] bytes, int size, int flags);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_host_listen(int maxPeers, [Out] byte[] error, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void sts_gns_host_allow(ulong peer, int allow);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void sts_gns_host_set_closed(int closed);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_host_input(ulong sender, byte[] bytes, int length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_host_poll_event(out ulong peer, out int state, out int reason, [Out] byte[] detail, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_host_send(ulong peer, byte[] bytes, int length, int flags);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_host_receive(out ulong peer, [Out] byte[] bytes, int capacity, out int flags, out int channel);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void sts_gns_host_close_peer(ulong peer, int reason, [MarshalAs(UnmanagedType.LPUTF8Str)] string detail, int linger);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sts_gns_begin_close();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void sts_gns_close();
}
