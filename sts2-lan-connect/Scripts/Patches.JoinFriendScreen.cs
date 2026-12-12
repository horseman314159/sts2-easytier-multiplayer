using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace Sts2LanConnect.Scripts;

internal static class JoinFriendScreenPatches
{
    private const string SidebarName = "Sts2EasyTierJoinSidebar";
    private const string NarrowSidebarButton = "Sts2EasyTierNarrowSidebarButton";
    private const string RejoinButtonName = "Sts2RejoinLastEasyTierRoom";
    private const string VaultLockedHintName = "Sts2EasyTierVaultLockedHint";
    private static EasyTierRoom? LastJoinedRoom => EasyTierRememberedRooms.Current.Guests.FirstOrDefault();
    private static bool _joiningRemote;
    private static readonly ConditionalWeakTable<NJoinFriendScreen, EasyTierFriendRoomBrowser> FriendRoomRows = new();

    private static bool RoomJoinBusy => _joiningRemote || EasyTierSteamInvites.IsBusy || EasyTierSession.IsRunning;

    private static void JoinDiscoveredRoom(NJoinFriendScreen screen, EasyTierSteamInvites.FriendRoom room)
    {
        if (RoomJoinBusy || !LanExpandedLobby.CheckAvailable()) return;
        SaveCurrentPlayerName(screen);
        if (room.Resume)
        {
            if (room.ResumeRequest is null && EasyTierSteamInvites.ResolveFriendResume(room) is { } known)
                TaskHelper.RunSafely(JoinRemoteAsync(screen, null, null, known));
            else
                EasyTierSteamInvites.JoinFriendRoom(screen, room);
        }
        else EasyTierSteamInvites.JoinFriendRoom(screen, room);
        if (FriendRoomRows.TryGetValue(screen, out var browser)) browser.Refresh(RoomJoinBusy);
    }

    // Only successful joins are stored locally. Never log or publish credentials.
    internal static void RememberJoinedRoom(EasyTierRoom room) => EasyTierRememberedRooms.RememberGuest(room);
    internal static EasyTierRoom? FindRememberedRoomViaMember(ulong member, string? marker) =>
        EasyTierRememberedRooms.Current.Guests.FirstOrDefault(room => EasyTierResumeLobby.MatchesMember(room, member, marker));
    internal static EasyTierRoom? FindRememberedRoom(string? marker) =>
        EasyTierRememberedRooms.Current.Guests.FirstOrDefault(room => EasyTierResumeLobby.Matches(room, marker));

    private const string HookedMetaKey = "sts2_lan_connect_join_hooks";

    internal static void EnsureLanJoinControls(NJoinFriendScreen screen)
    {
        try
        {
            InstallLanJoinControls(screen);
            RefreshStoredEndpoint(screen);
            RefreshStoredPlayerName(screen);
            if (FindJoinContainer(screen) is { } joinContainer)
            {
                bool hasRemembered = LastJoinedRoom is not null;
                if (joinContainer.GetNodeOrNull<Button>(RejoinButtonName) is { } recent)
                {
                    recent.Visible = hasRemembered;
                    recent.Disabled = _joiningRemote || EasyTierSteamInvites.IsBusy || EasyTierSession.IsRunning;
                }
                if (joinContainer.GetNodeOrNull<Label>(VaultLockedHintName) is { } lockedHint)
                {
                    lockedHint.Visible = !hasRemembered
                        && EasyTierRoomStore.HasVault
                        && EasyTierRememberedRooms.PersistenceLocked;
                }
            }
            if (screen.IsVisibleInTree()) PlaceJoinSidebar(screen);
            if (screen.IsVisibleInTree() && FriendRoomRows.TryGetValue(screen, out var discovery))
                discovery.Refresh(RoomJoinBusy);
        }
        catch (Exception ex)
        {
            Log.Error($"sts2_lan_connect failed to set up LAN join UI: {ex}");
        }
    }

    internal static void ScheduleEnsureLanJoinControls(NJoinFriendScreen screen, string source)
    {
        if (!GodotObject.IsInstanceValid(screen))
        {
            return;
        }

        if (!screen.HasMeta(HookedMetaKey))
        {
            screen.SetMeta(HookedMetaKey, true);
            screen.Connect(Node.SignalName.TreeEntered, Callable.From(() => QueueEnsureLanJoinControls(screen, "tree_entered")));
            screen.Connect(Node.SignalName.Ready, Callable.From(() => QueueEnsureLanJoinControls(screen, "ready")));
            screen.Connect(CanvasItem.SignalName.VisibilityChanged, Callable.From(() =>
            {
                if (!screen.IsVisibleInTree()) EasyTierSteamInvites.CancelFriendRoom(screen);
                QueueEnsureLanJoinControls(screen, "visibility_changed");
            }));
        }

        Callable.From(() => TryEnsureLanJoinControls(screen, source)).CallDeferred();
    }

    private static void QueueEnsureLanJoinControls(NJoinFriendScreen screen, string source)
    {
        Callable.From(() => TryEnsureLanJoinControls(screen, source)).CallDeferred();
    }

    private static void TryEnsureLanJoinControls(NJoinFriendScreen screen, string source)
    {
        if (!GodotObject.IsInstanceValid(screen) || !screen.IsInsideTree() || !screen.IsNodeReady())
        {
            return;
        }

        bool alreadyInstalled = FindJoinContainer(screen) != null;
        EnsureLanJoinControls(screen);
        if (!alreadyInstalled && FindJoinContainer(screen) != null)
        {
            Control buttonContainer = screen.GetNode<Control>("%ButtonContainer");
            Node? parent = buttonContainer.GetParent();
            Log.Info($"sts2_lan_connect injected LAN join UI via {source}; buttonContainer={buttonContainer.GetPath()}, parentType={parent?.GetType().FullName ?? "<null>"}");
        }
    }

    private static void InstallLanJoinControls(NJoinFriendScreen screen)
    {
        if (FindJoinContainer(screen) != null)
        {
            return;
        }

        Control nativePanel = screen.GetNode<Control>("Panel");
        PanelContainer sidebar = new()
        {
            Name = SidebarName
        };
        sidebar.Theme = EasyTierOverlayStyle.Controls;
        sidebar.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Panel(14));
        VBoxContainer container = new()
        {
            Name = LanConnectConstants.JoinContainerName,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkBegin
        };

        Label title = new()
        {
            Text = "LAN 直连",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };

        NMegaLineEdit endpointInput = new()
        {
            Name = LanConnectConstants.EndpointInputName,
            PlaceholderText = "输入 IPv4 或 IPv4:端口",
            TooltipText = "例如 192.168.1.20:33771",
            CustomMinimumSize = new Vector2(0, 32),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Text = LanConnectConfig.LastEndpoint
        };

        Button joinButton = new()
        {
            Name = LanConnectConstants.JoinButtonName,
            Text = "按 IP 加入",
            CustomMinimumSize = new Vector2(0, 32)
        };

        Label playerNameTitle = new()
        {
            Text = "联机昵称（可选）",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };

        NMegaLineEdit playerNameInput = new()
        {
            Name = LanConnectConstants.PlayerNameInputName,
            PlaceholderText = "留空则用默认名称",
            CustomMinimumSize = new Vector2(0, 32),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Text = LanConnectConfig.PreferredPlayerName
        };

        joinButton.Connect(Button.SignalName.Pressed, Callable.From(() => JoinByEndpoint(screen)));
        endpointInput.Connect(LineEdit.SignalName.TextSubmitted, Callable.From<string>(_ => JoinByEndpoint(screen)));
        playerNameInput.Connect(LineEdit.SignalName.TextSubmitted, Callable.From<string>(_ => SaveCurrentPlayerName(screen)));
        playerNameInput.Connect(Control.SignalName.FocusExited, Callable.From(() => SaveCurrentPlayerName(screen)));

        LineEdit roomCode = new()
        {
            PlaceholderText = "粘贴完整房间码",
            Secret = true,
            MaxLength = EasyTierRoom.MaxPastedCodeLength,
            CustomMinimumSize = new Vector2(0, 32),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        Button remoteJoin = new()
        {
            Text = "用房间码加入",
            TooltipText = "直接通过 EasyTier 连接，不需要切换 Steam 隐身状态。请向房主私下索取房间码。",
            CustomMinimumSize = new Vector2(0, 32)
        };
        var paste = new Button { Text = "粘贴", TooltipText = "从剪贴板读取房主发来的完整房间码", CustomMinimumSize = new Vector2(0, 32) };
        paste.Pressed += () =>
        {
            try
            {
                roomCode.Text = EasyTierRoom.Decode(DisplayServer.ClipboardGet()).Encode();
                roomCode.CaretColumn = roomCode.Text.Length;
            }
            catch (InvalidOperationException ex) { EasyTierUi.ShowFailure(ex); }
        };
        remoteJoin.Pressed += () => TaskHelper.RunSafely(JoinRemoteAsync(screen, roomCode, remoteJoin));
        roomCode.TextSubmitted += _ => TaskHelper.RunSafely(JoinRemoteAsync(screen, roomCode, remoteJoin));
        container.AddThemeConstantOverride("separation", 7);
        container.AddChild(new Label { Text = "远程房间码" });
        var codeActions = new HBoxContainer();
        paste.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        remoteJoin.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        codeActions.AddChild(paste);
        codeActions.AddChild(remoteJoin);
        container.AddChild(roomCode);
        container.AddChild(codeActions);
        Button rejoin = new() { Name = RejoinButtonName, Text = "重进上次远程房间", Visible = LastJoinedRoom is not null };
        rejoin.Pressed += () =>
        {
            if (LastJoinedRoom is { } room)
                TaskHelper.RunSafely(JoinRemoteAsync(screen, roomCode, remoteJoin, room));
        };
        container.AddChild(rejoin);
        Label vaultLockedHint = new()
        {
            Name = VaultLockedHintName,
            Text = "已加密保存的房间码尚未解锁，请在「EasyTier 节点设置」输入口令解锁后再使用重进。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            Visible = LastJoinedRoom is null && EasyTierRoomStore.HasVault && EasyTierRememberedRooms.PersistenceLocked
        };
        vaultLockedHint.AddThemeFontSizeOverride("font_size", 14);
        vaultLockedHint.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Muted);
        container.AddChild(vaultLockedHint);
        container.AddChild(new HSeparator());
        container.AddChild(title);
        container.AddChild(endpointInput);
        container.AddChild(joinButton);
        container.AddChild(playerNameTitle);
        container.AddChild(playerNameInput);

        sidebar.AddChild(container);
        EasyTierOverlayFont.Apply(sidebar);
        // Only the manual room code, direct LAN and nickname fields go in the sidebar.
        screen.AddChild(sidebar);
        screen.MoveChild(sidebar, nativePanel.GetIndex() + 1);
        var narrowButton = new Button
        {
            Name = NarrowSidebarButton,
            Text = "EasyTier / LAN",
            CustomMinimumSize = new Vector2(0, 32),
            Theme = EasyTierOverlayStyle.Controls,
            Visible = false
        };
        EasyTierOverlayFont.Apply(narrowButton);
        screen.AddChild(narrowButton);
        screen.MoveChild(narrowButton, sidebar.GetIndex() + 1);
        FriendRoomRows.Add(screen, new EasyTierFriendRoomBrowser(screen, nativePanel,
            room => JoinDiscoveredRoom(screen, room)));
        narrowButton.Pressed += () =>
        {
            sidebar.SetMeta("narrow_expanded", !sidebar.Visible);
            PlaceJoinSidebar(screen);
        };
    }

    private static void PlaceJoinSidebar(NJoinFriendScreen screen)
    {
        if (screen.GetNodeOrNull<PanelContainer>(SidebarName) is not { } sidebar
            || screen.GetNodeOrNull<Control>("Panel") is not { } native
            || screen.GetNodeOrNull<Button>(NarrowSidebarButton) is not { } narrowButton)
            return;

        const float edge = 12, gap = 16, preferredWidth = 340, minDockedWidth = 220;
        Rect2 rect = native.GetRect();
        float available = screen.Size.X - rect.End.X - edge - gap;
        bool docked = available >= minDockedWidth;
        narrowButton.Visible = !docked;
        if (docked)
        {
            sidebar.Visible = true;
            sidebar.Position = new Vector2(rect.End.X + gap, rect.Position.Y);
            sidebar.Size = new Vector2(Mathf.Min(available, preferredWidth), sidebar.GetCombinedMinimumSize().Y);
        }
        else
        {
            // Only use an overlapping fallback when the user explicitly opens it on a very
            // narrow viewport. The regular Steam list remains unobstructed by default.
            float buttonWidth = narrowButton.GetCombinedMinimumSize().X;
            narrowButton.Position = new Vector2(screen.Size.X - edge - buttonWidth, edge);
            sidebar.Visible = sidebar.HasMeta("narrow_expanded") && sidebar.GetMeta("narrow_expanded").AsBool();
            float width = Mathf.Min(preferredWidth, screen.Size.X - 2 * edge);
            sidebar.Position = new Vector2(screen.Size.X - edge - width, narrowButton.Position.Y + narrowButton.Size.Y + 8);
            sidebar.Size = new Vector2(width, sidebar.GetCombinedMinimumSize().Y);
        }
    }

    private static void RefreshStoredEndpoint(NJoinFriendScreen screen)
    {
        NMegaLineEdit? endpointInput = FindEndpointInput(screen);
        if (endpointInput != null && string.IsNullOrWhiteSpace(endpointInput.Text))
        {
            endpointInput.Text = LanConnectConfig.LastEndpoint;
        }
    }

    private static void RefreshStoredPlayerName(NJoinFriendScreen screen)
    {
        NMegaLineEdit? playerNameInput = FindPlayerNameInput(screen);
        if (playerNameInput == null || playerNameInput.HasFocus())
        {
            return;
        }

        string preferredName = LanConnectConfig.PreferredPlayerName;
        if (!string.Equals(playerNameInput.Text, preferredName, StringComparison.Ordinal))
        {
            playerNameInput.Text = preferredName;
        }
    }

    private static void JoinByEndpoint(NJoinFriendScreen screen)
    {
        if (_joiningRemote || EasyTierSteamInvites.IsBusy || !LanExpandedLobby.CheckAvailable()) return;
        SaveCurrentPlayerName(screen);

        NMegaLineEdit? endpointInput = FindEndpointInput(screen);
        if (endpointInput == null)
        {
            LanConnectPopupUtil.ShowInfo("LAN 输入框未找到，请重新打开加入页面。");
            return;
        }

        string raw = endpointInput.Text.Trim();
        if (!LanConnectNetUtil.TryParseEndpoint(raw, out string ip, out ushort port, out string error))
        {
            LanConnectPopupUtil.ShowInfo(error);
            return;
        }

        LanConnectConfig.LastEndpoint = raw;
        ulong netId = LanConnectConfig.ClientNetId;
        ENetClientConnectionInitializer initializer = new(netId, ip, port);
        TaskHelper.RunSafely(screen.JoinGameAsync(initializer));
    }

    internal static async Task JoinQuickReloadAsync(NJoinFriendScreen screen, EasyTierRoom room, NSubmenuStack stack, ulong confirmedSeat)
    {
        await Task.Yield();
        if (GodotObject.IsInstanceValid(screen) && screen.IsInsideTree() && screen.IsVisibleInTree())
        {
            await JoinRemoteAsync(screen, null, null, room, quickReload: true, confirmedSeat: confirmedSeat);
            if (GodotObject.IsInstanceValid(stack) && stack.IsInsideTree())
                EasyTierResumeLobby.AutoReadyGuest(stack.Peek(), room);
        }
    }

    private static async Task JoinRemoteAsync(NJoinFriendScreen screen, LineEdit? input, Button? button, EasyTierRoom? knownRoom = null, bool quickReload = false, ulong? confirmedSeat = null)
    {
        bool blockedByNetwork = quickReload && knownRoom is not null
            ? !EasyTierSession.CanStartQuickReload(knownRoom, host: false) : EasyTierSession.IsRunning;
        if (_joiningRemote || EasyTierSteamInvites.IsBusy || blockedByNetwork
            || button?.Disabled == true || (knownRoom is null && input is null) || !LanExpandedLobby.CheckAvailable()) return;
        _joiningRemote = true;
        if (button is not null) button.Disabled = true;
        bool OnJoinScreen() => GodotObject.IsInstanceValid(screen) && screen.IsInsideTree() && screen.IsVisibleInTree();
        using var progress = quickReload ? null : EasyTierConnectProgress.Begin(false,
            EasyTierConnectProgress.Stage.GuestLocal, OnJoinScreen);
        EasyTierSession.Lease? lease = null;
        try
        {
            EasyTierRoom room;
            try { room = knownRoom ?? EasyTierRoom.Decode(input!.Text); }
            catch (InvalidOperationException)
            {
                EasyTierDiagnostics.Note(null, "easy.room.input_invalid");
                throw;
            }
            SaveCurrentPlayerName(screen);
            lease = await EasyTierSession.StartAsync(room, host: false, quickReload: quickReload, progress: progress);
            progress?.Token.ThrowIfCancellationRequested();
            if (!OnJoinScreen())
            {
                EasyTierSession.Stop(lease);
                return;
            }

            // ENet owns the actual peer handshake; room codes are never saved as LAN addresses.
            if (input is not null) input.Text = "";
            EasyTierClientInitializer initializer = new(confirmedSeat ?? LanConnectConfig.ClientNetId, lease);
            progress?.MarkNativeEntry();
            await screen.JoinGameAsync(initializer);
            bool joined = GodotObject.IsInstanceValid(screen) && !screen.IsVisibleInTree()
                && EasyTierSession.GetHudGameService() is { IsConnected: true } service
                && ReferenceEquals(room, EasyTierSession.GetRoomForService(service, host: false));
            progress?.FinishJoin(joined);
            if (joined) RememberJoinedRoom(room);
            else EasyTierSession.Stop(lease);
        }
        catch (OperationCanceledException)
        {
            progress?.FinishCancelled();
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
        }
        catch (Exception ex)
        {
            progress?.FinishJoin(false);
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
            EasyTierUi.ShowFailure(ex);
        }
        finally
        {
            _joiningRemote = false;
            if (button is not null && GodotObject.IsInstanceValid(button)) button.Disabled = false;
        }
    }

    private static Control? FindJoinContainer(NJoinFriendScreen screen)
    {
        return screen.FindChild(LanConnectConstants.JoinContainerName, recursive: true, owned: false) as Control;
    }

    private static NMegaLineEdit? FindEndpointInput(NJoinFriendScreen screen)
    {
        return screen.FindChild(LanConnectConstants.EndpointInputName, recursive: true, owned: false) as NMegaLineEdit;
    }

    private static NMegaLineEdit? FindPlayerNameInput(NJoinFriendScreen screen)
    {
        return screen.FindChild(LanConnectConstants.PlayerNameInputName, recursive: true, owned: false) as NMegaLineEdit;
    }

    private static void SaveCurrentPlayerName(NJoinFriendScreen screen)
    {
        NMegaLineEdit? playerNameInput = FindPlayerNameInput(screen);
        if (playerNameInput == null)
        {
            return;
        }

        LanConnectConfig.PreferredPlayerName = playerNameInput.Text;
        if (!string.Equals(playerNameInput.Text, LanConnectConfig.PreferredPlayerName, StringComparison.Ordinal))
        {
            playerNameInput.Text = LanConnectConfig.PreferredPlayerName;
        }
    }
}
