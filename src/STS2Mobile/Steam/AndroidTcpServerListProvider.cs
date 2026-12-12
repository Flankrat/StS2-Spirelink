using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.Discovery;

namespace STS2Mobile.Steam;

// Steam CM servers that speak plain TCP, for Android (which must not use WebSockets: the
// managed TLS stream aborts the process there).
//
// SteamKit asks Steam's directory with ISteamDirectory/GetCMListForConnect and keeps only the
// servers of the configured protocol. Since about Dec 11 2026 that call lists only websocket
// servers, so on Android SteamKit was left with no server at all and every connect timed out
// ("[Connection] Connect timed out"), including sign-in, sync and update checks. The older
// ISteamDirectory/GetCMList still lists TCP servers, and they still accept connections, so
// this provider reads that list instead (through the Java HTTP bridge, like all of SteamKit's
// Android HTTP). Directory fetching is turned off in SteamConnectionConfigurationFactory so
// SteamKit doesn't replace this list with the websocket-only one.
internal sealed class AndroidTcpServerListProvider : IServerListProvider
{
    private const string CmListUrl = "https://api.steampowered.com/ISteamDirectory/GetCMList/v1/?cellid=0";
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(6);

    // Shared by every connection in the process: one fetch serves them all.
    private static readonly SemaphoreSlim FetchGate = new(1, 1);
    private static List<ServerRecord> _cached = new();
    private static DateTime _fetchedUtc = DateTime.MinValue;

    // Recent enough that SteamKit doesn't consider the list stale.
    public DateTime LastServerListRefresh => _cached.Count > 0 ? DateTime.UtcNow : DateTime.MinValue;

    public async Task<IEnumerable<ServerRecord>> FetchServerListAsync()
    {
        await FetchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cached.Count > 0 && DateTime.UtcNow - _fetchedUtc < RefreshAfter)
                return _cached;
            try
            {
                var fresh = await DownloadAsync().ConfigureAwait(false);
                if (fresh.Count > 0)
                {
                    _cached = fresh;
                    _fetchedUtc = DateTime.UtcNow;
                    PatchHelper.Log($"[Connection] Steam TCP server list: {fresh.Count} servers");
                }
                else
                {
                    PatchHelper.Log("[Connection] Steam TCP server list came back empty");
                }
            }
            catch (Exception ex)
            {
                // Keep using the last good list, if there is one.
                PatchHelper.Log($"[Connection] Steam TCP server list fetch failed: {ex.GetType().Name}: {ex.Message}");
            }
            return _cached;
        }
        finally
        {
            FetchGate.Release();
        }
    }

    // SteamKit would hand back what it learned from the directory (websocket servers only now):
    // ignore it and keep our TCP list.
    public Task UpdateServerListAsync(IEnumerable<ServerRecord> endpoints) => Task.CompletedTask;

    private static async Task<List<ServerRecord>> DownloadAsync()
    {
        using var client = AndroidJavaHttpMessageHandler.CreateClient(HttpClientPurpose.WebAPI);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var json = await client.GetStringAsync(CmListUrl, cts.Token).ConfigureAwait(false);
        return Parse(json);
    }

    // response.serverlist is a list of "ip:port" strings for TCP servers.
    internal static List<ServerRecord> Parse(string json)
    {
        var result = new List<ServerRecord>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("response", out var response)
            || !response.TryGetProperty("serverlist", out var list)
            || list.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && IPEndPoint.TryParse(item.GetString() ?? "", out var endpoint)
                && endpoint.Port > 0)
                result.Add(ServerRecord.CreateSocketServer(endpoint));
        }
        return result.DistinctBy(r => r.EndPoint.ToString()).ToList();
    }
}
