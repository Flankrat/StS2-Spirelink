using System;
using Godot;

namespace STS2Mobile.Patches;
internal static partial class LanMultiplayerPatcher
{
    private static void OnManualJoinPressed(object screen)
    {
        if (_ipLineEdit == null || !GodotObject.IsInstanceValid(_ipLineEdit))
            return;
        var raw = _ipLineEdit.Text.Trim();
        if (string.IsNullOrEmpty(raw))
            return;
        // A friend's Steam ID joins over Steam; anything else is a LAN address.
        if (TryParseSteamId(raw, out var steamHost))
        {
            SaveLastIp(raw);
            JoinSteamHost(screen, steamHost);
            return;
        }
        // Text that is meant as a Steam ID but isn't a valid one must not be tried as a LAN
        // address: the game would spin on "Loading..." connecting to a host that isn't there.
        if (IsAllDigits(raw) || raw.Contains("steamcommunity", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("[U:", StringComparison.OrdinalIgnoreCase))
        {
            SetSteamStatus(raw.Contains("/id/", StringComparison.OrdinalIgnoreCase)
                ? "Custom profile links can't be used. Enter your friend's friend code instead (Steam > Add a friend)."
                : "That isn't a valid Steam ID or friend code.");
            return;
        }
        var(ip, port) = ParseIpPort(raw);
        SaveLastIp(raw);
        JoinViaIp(screen, ip, port);
    }

    private static void JoinViaIp(object screen, string ip, int port)
    {
        if (_joinInProgress)
            return;
        try
        {
            var connInit = _eNetClientConnInitCtor.Invoke(new object[] { Player2Id, ip, (ushort)port });
            StartJoin(screen, connInit, $"Joining LAN game at {ip}:{port}");
        }
        catch (Exception ex)
        {
            _joinInProgress = false;
            PatchHelper.Log($"JoinViaIp error: {ex}");
        }
    }

    private static (string ip, int port) ParseIpPort(string input)
    {
        if (input.Contains(':'))
        {
            var parts = input.Split(':');
            if (parts.Length == 2 && int.TryParse(parts[1], out int port) && port >= MinPort && port <= MaxPort)
                return (parts[0], port);
        }

        return (input, GamePort);
    }

    private static LineEdit ApplyJoinScreenUi(Node screen, object noFriendsLabel, Action onManualJoinPressed)
    {
        var titleLabel = screen.GetNode("TitleLabel");
        _setTextAutoSize?.Invoke(titleLabel, new object[] { "JOIN A GAME" });
        if (noFriendsLabel != null)
            _setTextAutoSize?.Invoke(noFriendsLabel, new object[] { "Looking for LAN and Steam games..." });
        var ipEdit = CreateIpEdit();
        var joinButton = CreateJoinButton();
        var ipContainer = CreateIpContainer(ipEdit, joinButton);
        screen.AddChild(ipContainer);
        var status = CreateSteamStatus();
        screen.AddChild(status);
        ConnectJoinActions(ipEdit, joinButton, onManualJoinPressed);
        KeepClearOfRefreshButton(screen, ipContainer, status);
        return ipEdit;
    }

    // The game's Refresh button sits in the bottom area too and covered the status line. Put the
    // status just above it and the address row just below it, and redo that whenever it moves.
    private static void KeepClearOfRefreshButton(Node screen, Control ipContainer, Control status)
    {
        if (screen is not Control screenControl || screen.GetNodeOrNull("%RefreshButton") is not Control refresh)
            return;
        void Layout()
        {
            if (!GodotObject.IsInstanceValid(screenControl) || !GodotObject.IsInstanceValid(refresh)
                || !GodotObject.IsInstanceValid(ipContainer) || !GodotObject.IsInstanceValid(status))
                return;
            var height = screenControl.Size.Y;
            if (height <= 0 || !refresh.Visible)
                return;
            // Refresh's rectangle in the screen's own units (offsets are measured in those).
            var toScreen = screenControl.GetGlobalTransform().AffineInverse();
            var rect = refresh.GetGlobalRect();
            var top = (toScreen * rect.Position).Y;
            var bottom = (toScreen * rect.End).Y;
            // Status: the line right above Refresh (offsets count up from the screen's bottom).
            status.OffsetBottom = top - height - 4;
            status.OffsetTop = status.OffsetBottom - 34;
            // Address row: start below Refresh, but stay at least 60 tall.
            ipContainer.OffsetTop = Math.Min(Math.Max(-100f, bottom - height + 6), -80f);
        }
        refresh.Connect(Control.SignalName.ItemRectChanged, Callable.From(Layout));
        screenControl.Connect(Control.SignalName.Resized, Callable.From(Layout));
        Callable.From(Layout).CallDeferred();
    }

    private static LineEdit CreateIpEdit()
    {
        var ipEdit = new LineEdit();
        ipEdit.PlaceholderText = "LAN host IP, or a friend's Steam friend code";
        ipEdit.Text = LoadLastIp();
        ipEdit.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        ipEdit.AddThemeFontSizeOverride("font_size", EntryFontSize);
        return ipEdit;
    }

    private static Button CreateJoinButton()
    {
        var joinButton = new Button();
        joinButton.Text = "JOIN";
        joinButton.CustomMinimumSize = new Vector2(100, 0);
        joinButton.AddThemeFontSizeOverride("font_size", EntryFontSize);
        return joinButton;
    }

    private static HBoxContainer CreateIpContainer(LineEdit ipEdit, Button joinButton)
    {
        var ipContainer = new HBoxContainer();
        ipContainer.Name = "LanIpEntry";
        ipContainer.AddThemeConstantOverride("separation", ContainerSeparation);
        ipContainer.AnchorLeft = 0.15f;
        ipContainer.AnchorRight = 0.85f;
        ipContainer.AnchorTop = 1.0f;
        ipContainer.AnchorBottom = 1.0f;
        ipContainer.OffsetTop = -100;
        ipContainer.OffsetBottom = -20;
        ipContainer.AddChild(ipEdit);
        ipContainer.AddChild(joinButton);
        return ipContainer;
    }

    private static void ConnectJoinActions(LineEdit ipEdit, Button joinButton, Action onManualJoinPressed)
    {
        joinButton.Connect("pressed", Callable.From(onManualJoinPressed));
        ipEdit.Connect("text_submitted", Callable.From<string>(_ => onManualJoinPressed()));
    }

    private static void UpdateScreenContext()
    {
        try
        {
            var instance = _activeScreenContextInstance?.GetValue(null);
            _activeScreenContextUpdate?.Invoke(instance, null);
        }
        catch (Exception ex)
        {
            if (!_screenContextUpdateFailureLogged)
            {
                _screenContextUpdateFailureLogged = true;
                PatchHelper.Log($"LAN screen context update failed: {ex.Message}");
            }
        }
    }

    private static string LoadLastIp()
    {
        try
        {
            var config = new ConfigFile();
            if (config.Load(LastIpConfigPath) == Error.Ok)
                return (string)config.GetValue(LastIpSection, LastIpKey, "");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Failed to load LAN last IP config: {ex.Message}");
        }

        return "";
    }

    private static void SaveLastIp(string ip)
    {
        try
        {
            var config = new ConfigFile();
            config.SetValue(LastIpSection, LastIpKey, ip);
            config.Save(LastIpConfigPath);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"Failed to save LAN last IP config: {ex.Message}");
        }
    }
}
