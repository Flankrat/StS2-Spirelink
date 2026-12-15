using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.Internal;

namespace STS2Mobile.Steam.Multiplayer;

// Steps shared by joining (SteamMultiplayerSession) and hosting (SteamHostSession): trusting
// Valve's certificate authorities, getting this session's network certificate, and telling
// Steam the account is "in" StS2.
internal static class SteamP2PSetup
{
    private static readonly string NetworkConfigUrl = "https://api.steampowered.com/ISteamApps/GetSDRConfig/v1/?appid=" + SteamFriendLobbies.AppId;
    private static readonly TimeSpan CertificateJobTimeout = TimeSpan.FromSeconds(30);

    // Steam publishes which certificate authorities sign networking certificates; the native
    // library refuses certificates from anyone else.
    internal static async Task LoadValveAuthoritiesAsync(NativeGns native, CancellationToken cancellationToken)
    {
        using var http = AndroidJavaHttpMessageHandler.CreateClient(HttpClientPurpose.WebAPI);
        var text = await http.GetStringAsync(NetworkConfigUrl, cancellationToken);
        using var json = JsonDocument.Parse(text);
        var root = json.RootElement;
        if (!root.TryGetProperty("success", out var ok) || !ok.GetBoolean() || !root.TryGetProperty("certs", out var certs))
            throw new MultiplayerException("certificate", "Steam's network settings could not be loaded. Try again.");
        foreach (var cert in certs.EnumerateArray())
            native.AddAuthority(cert.GetString());
        if (root.TryGetProperty("revoked_keys", out var revoked))
            foreach (var key in revoked.EnumerateArray())
                native.RevokeAuthority(key.ValueKind == JsonValueKind.String ? ulong.Parse(key.GetString()) : key.GetUInt64());
    }

    // Steam's own job timer defaults to 10 s; waiting longer outside it changes nothing, so the
    // job itself gets 30 s, with one retry. lostReason is non-null once the session has ended.
    internal static async Task<SteamNetworking.NetworkingCertificateCallback> RequestCertificateAsync(
        SteamClient client, NativeGns native, Func<string> lostReason, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (lostReason() is { } lost)
                throw new MultiplayerException("certificate", lost);
            try
            {
                var job = client.GetHandler<SteamNetworking>().RequestNetworkingCertificate(SteamFriendLobbies.AppId, native.PublicKey());
                job.Timeout = CertificateJobTimeout;
                var reply = await job.ToTask().WaitAsync(CertificateJobTimeout + TimeSpan.FromSeconds(5), cancellationToken);
                if (reply.Certificate is not { Length: > 0 } || reply.CASignature is not { Length: 64 } || reply.CAKeyID == 0)
                    throw new MultiplayerException("certificate", "Steam sent an empty or invalid network certificate.");
                return reply;
            }
            catch (Exception e) when ((e is TaskCanceledException or TimeoutException) && !cancellationToken.IsCancellationRequested && attempt < 2)
            {
                MultiplayerReport.Note("certificate request timed out; retrying");
                await Task.Delay(400, cancellationToken);
            }
            catch (Exception e) when ((e is TaskCanceledException or TimeoutException) && !cancellationToken.IsCancellationRequested)
            {
                throw new MultiplayerException("certificate", "Steam did not answer the network certificate request. Try again.", e);
            }
        }
    }

    // Tells Steam this account is "in" StS2 (or no longer in it), which the certificate request
    // expects and which friends see in their friends list.
    internal static void SetGameContext(SteamClient client, bool playing)
    {
        var message = new ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayed);
        if (playing)
            message.Body.games_played.Add(new CMsgClientGamesPlayed.GamePlayed { game_id = SteamFriendLobbies.AppId });
        client.Send(message);
    }
}
