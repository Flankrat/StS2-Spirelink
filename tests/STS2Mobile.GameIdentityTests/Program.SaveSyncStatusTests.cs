using System;
using System.IO;
using System.Net.Sockets;
using STS2Mobile.Steam;

namespace STS2Mobile.GameIdentityTests;

internal static partial class Program
{
    // A failed download or sign-in hiccup used to mark cloud saves "Sync failed". Only a sign-in
    // that must be redone or a missing network say anything about saves.
    private static void SessionFailuresOnlyAffectSyncWhenRelevant()
    {
        Equal(SaveSyncService.SessionFailureEffect.None,
            SaveSyncService.EffectOfSessionFailure(new IOException("connection reset during download")),
            "A dropped download is not a sync failure");
        Equal(SaveSyncService.SessionFailureEffect.None,
            SaveSyncService.EffectOfSessionFailure(new TimeoutException()),
            "A timeout is not a sync failure");
        Equal(SaveSyncService.SessionFailureEffect.Offline,
            SaveSyncService.EffectOfSessionFailure(new InvalidOperationException("wrapped", new SocketException((int)SocketError.NetworkUnreachable))),
            "No network means saves are offline");
    }
}
