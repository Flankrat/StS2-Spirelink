using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace STS2Mobile.Steam.Multiplayer;

// Relay (TURN) servers for joins where no direct route works, e.g. mobile data behind carrier NAT.
// The relay only forwards packets that are already encrypted end to end, and the host needs no
// setup: it just sees one more address for the phone.
//
// For now the settings come from a small text file in the app's data folder (relay.cfg), so the
// relay can be tested before a hosted relay exists:
//   server=host:port[,host:port...]
//   username=name[,name...]      one per server
//   password=secret[,secret...]  one per server
//   relay_only=true              testing: send everything through the relay
// No file means no relay: direct connections only, as before.
internal sealed record RelaySettings(string Servers, string Usernames, string Passwords, bool RelayOnly)
{
    internal const string FileName = "relay.cfg";

    internal int ServerCount => Split(Servers).Count;

    // Safe for logs: server addresses and mode, never the logins.
    internal string Describe() => (RelayOnly ? "relay-only via " : "relay fallback via ") + Servers;

    // A record's generated ToString lists every property, Passwords included; logging the object
    // by mistake ($"{relay}") must not print them.
    public override string ToString() => Describe();

    // Reads user://relay.cfg; null when the file is missing or empty. Bad settings throw, so a
    // typo in a test file is reported instead of silently testing the wrong thing.
    internal static RelaySettings Load()
    {
        string path;
        try { path = Godot.ProjectSettings.GlobalizePath("user://" + FileName); }
        catch (Exception) { return null; }
        return File.Exists(path) ? Parse(File.ReadAllText(path)) : null;
    }

    internal static RelaySettings Parse(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lineNumber = 0;
        foreach (var raw in (text ?? "").Split('\n'))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var equals = line.IndexOf('=');
            // The line number only, never the text: a typo like "password hunter2" would put the
            // password in the on-screen error and in the multiplayer report.
            if (equals <= 0)
                throw new FormatException($"{FileName}: line {lineNumber} is not key=value.");
            values[line[..equals].Trim()] = line[(equals + 1)..].Trim();
        }

        var servers = Join(values.GetValueOrDefault("server", ""));
        if (servers.Length == 0)
            return null;
        var users = Join(values.GetValueOrDefault("username", ""));
        var passes = Join(values.GetValueOrDefault("password", ""));
        var count = Split(servers).Count;
        // Valve's library treats every server as login-free if the list lengths differ, which
        // would fail later with a confusing "401", so catch it here.
        if ((users.Length > 0 || passes.Length > 0) && (Split(users).Count != count || Split(passes).Count != count))
            throw new FormatException($"{FileName}: give one username and one password per server.");
        if (Split(servers).Any(s => !s.Contains(':')))
            throw new FormatException($"{FileName}: each server needs a port, like relay.example.com:3478.");
        var relayOnly = values.TryGetValue("relay_only", out var flag) && flag.Equals("true", StringComparison.OrdinalIgnoreCase);
        return new RelaySettings(servers, users, passes, relayOnly);
    }

    private static List<string> Split(string list) =>
        list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    // Normalizes "a , b" to "a,b" (the native side splits on commas only).
    private static string Join(string list) => string.Join(",", Split(list));
}
