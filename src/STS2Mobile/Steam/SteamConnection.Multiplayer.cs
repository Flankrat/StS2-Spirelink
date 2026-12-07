using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;

namespace STS2Mobile.Steam;

// What Steam multiplayer needs from a connection: the raw client (lobbies, friends, P2P
// signaling and the networking certificate are SteamKit handlers on it), callback
// subscriptions, and a way to keep it connected for as long as a game session lasts.
internal sealed partial class SteamConnection
{
    internal SteamClient Client => _client;

    internal bool IsLoggedOn => IsConnected && _client.SteamID != null;

    internal ulong SelfSteamId => _client.SteamID?.ConvertToUInt64() ?? 0;

    // Callbacks run on this connection's callback thread. Dispose the result to unsubscribe.
    internal IDisposable Subscribe<T>(Action<T> callback) where T : CallbackMsg
        => _callbackManager.Subscribe(callback);

    // Connects and logs on if needed (blocking work moved off the caller's thread).
    internal async Task<SteamClient> GetLoggedOnClientAsync(CancellationToken cancellationToken)
    {
        await Task.Run(() => EnsureConnected(cancellationToken), cancellationToken).ConfigureAwait(false);
        if (!IsLoggedOn)
            throw new IOException("The Steam session did not finish logging on.");
        return _client;
    }

    // Steam sends the friends list right after logon; lobby lookups need it first.
    internal Task WaitForFriendsListAsync(CancellationToken cancellationToken)
        => _friendsListReceived.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);

    // Keeps the connection from idling out while held (a multiplayer game sends nothing through
    // the connection's own request methods, which is what normally resets the idle timer).
    internal IDisposable HoldOpen()
    {
        SuspendIdleTimeout();
        return new OpenHold(this);
    }

    private sealed class OpenHold(SteamConnection owner) : IDisposable
    {
        private SteamConnection _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ResumeIdleTimeout();
    }
}
