using SteamKit2;
using SteamKit2.Internal;

namespace STS2Mobile.Steam;

internal sealed partial class SteamConnection
{
    // loginId: Steam keeps one session per account and login id. A second connection on the same
    // phone (multiplayer next to cloud sync) needs its own id, or each would log the other off.
    // 0 keeps SteamKit's default.
    internal SteamConnection(string accountName, string refreshToken, int idleTimeoutMs = 30_000, uint loginId = 0)
    {
        _accountName = accountName;
        _refreshToken = refreshToken;
        _defaultIdleTimeoutMs = idleTimeoutMs;
        _loginId = loginId;

        var config = SteamConnectionConfigurationFactory.Create();
        _client = new SteamClient(config);
        _callbackManager = new CallbackManager(_client);
        _steamUser = _client.GetHandler<SteamUser>();
        _steamApps = _client.GetHandler<SteamApps>();
        _steamContent = _client.GetHandler<SteamContent>();
        _steamCloud = _client.GetHandler<SteamCloud>();
        _unifiedMessages = _client.GetHandler<SteamUnifiedMessages>();
        _unifiedMessages.CreateService<Cloud>();
        _publishedFile = _unifiedMessages.CreateService<PublishedFile>();
        _callbackPump = new SteamCallbackPump(
            _callbackManager,
            "SteamConnectionCallbacks",
            msg => PatchHelper.Log($"[Connection] {msg}"),
            EnterBackoff);

        RegisterCallbacks();
        _callbackManager.Subscribe<SteamFriends.FriendsListCallback>(_ => _friendsListReceived.TrySetResult());
    }
}
