using System;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.DailyRun;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Timeline.Epochs;

namespace Sts2LanConnect.Scripts;

internal static class LanConnectHostFlow
{
    private static bool _useLanHostOnce;

    public static void QueueLanHost()
    {
        _useLanHostOnce = true;
    }

    public static bool ConsumeQueuedLanHost()
    {
        if (!_useLanHostOnce)
        {
            return false;
        }

        _useLanHostOnce = false;
        return true;
    }

    internal static bool DreadUnlocked() => SaveManager.Instance.IsEpochRevealed<DreadEpoch>();

    public static async Task StartLanHostAsync(GameMode gameMode, Control loadingOverlay, NSubmenuStack stack, bool remote = false)
    {
        if (!LanExpandedLobby.CheckAvailable() || loadingOverlay.Visible) return;
        if (gameMode == GameMode.Dread && !DreadUnlocked())
        {
            LanConnectPopupUtil.ShowInfo("当前存档尚未在原版解锁恐惧模式。");
            return;
        }
        loadingOverlay.Visible = true;
        using var progress = remote ? EasyTierConnectProgress.Begin(true, EasyTierConnectProgress.Stage.HostLocal) : null;

        EasyTierSession.Lease? lease = null;
        try
        {
            EasyTierRoom? room = remote ? EasyTierRoom.Create() : null;
            if (room is not null)
            {
                NSubmenu? from = stack.Peek();
                lease = await EasyTierSession.StartAsync(room, host: true, progress: progress);
                if (!GodotObject.IsInstanceValid(stack) || !stack.IsInsideTree()
                    || !ReferenceEquals(stack.Peek(), from))
                {
                    EasyTierSession.Stop(lease);
                    return;
                }
            }

            progress?.Set(EasyTierConnectProgress.Stage.HostLobby);
            NetHostGameService? netService = TryStartLanHost();
            if (netService == null)
            {
                EasyTierSession.Stop(lease);
                return;
            }

            if (lease is not null)
            {
                EasyTierResumeLobby.ForgetHostedRoom();
                EasyTierSession.AttachGameService(lease, netService);
            }
            PushNewRunHostScreen(gameMode, stack, netService);

            await Task.Yield();
            if (room is not null)
            {
                EasyTierSession.EnsureCurrent(lease!);
                if (stack.Peek() is { } lobbyScreen)
                    EasyTierSteamInvites.BindHost(room, lobbyScreen);
                progress?.Finish(EasyTierConnectProgress.Stage.HostReady);
                EasyTierDiagnostics.Note(lease!.Diagnostic, "game.host.lobby_ready");
                EasyTierUi.ShowRoomCode(room, dread: gameMode == GameMode.Dread);
                return;
            }
            LanConnectPopupUtil.ShowEndpointOptions(
                "LAN 主机已启动。\n把下面任一可达地址发给好友：",
                LanConnectNetUtil.GetLanAddressCandidates(),
                "同机双开测试请使用 127.0.0.1:33771。");
        }
        catch (OperationCanceledException) when (remote)
        {
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
        }
        catch (Exception ex) when (remote)
        {
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
            progress?.Finish(EasyTierConnectProgress.Stage.HostFailed);
            EasyTierUi.ShowFailure(ex);
        }
        catch
        {
            NErrorPopup? popup = NErrorPopup.Create(new NetErrorInfo(NetError.InternalError, selfInitiated: false));
            if (popup != null)
            {
                NModalContainer.Instance?.Add(popup);
            }

            throw;
        }
        finally
        {
            if (GodotObject.IsInstanceValid(loadingOverlay)) loadingOverlay.Visible = false;
        }
    }

    public static async Task StartLanContinueAsync(Control loadingOverlay, NSubmenuStack stack,
        bool remote = false, EasyTierRoom? previousRoom = null, SerializableRun? checkpoint = null, bool autoReady = false,
        bool renewRoom = false)
    {
        if (!LanExpandedLobby.CheckAvailable() || loadingOverlay.Visible) return;
        loadingOverlay.Visible = true;
        using var progress = remote && !autoReady
            ? EasyTierConnectProgress.Begin(true, EasyTierConnectProgress.Stage.HostSave) : null;
        EasyTierSession.Lease? lease = null;
        NetHostGameService? netService = null;
        bool startingRemote = false;
        try
        {
            var loadResult = checkpoint is null
                ? SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(LanConnectConstants.LanHostNetId) : null;
            SerializableRun? run = checkpoint ?? loadResult?.SaveData;
            if (run is null || (loadResult is not null && !loadResult.Success))
            {
                progress?.Finish(EasyTierConnectProgress.Stage.HostFailed);
                LanConnectPopupUtil.ShowInfo("没有可继续的 LAN / EasyTier 多人存档。请用原房主和原存档槽；原版 Steam 存档不能用此入口。");
                return;
            }

            if (run.Players.Count > LanConnectConstants.DefaultMaxPlayers)
            {
                progress?.Finish(EasyTierConnectProgress.Stage.HostFailed);
                LanConnectPopupUtil.ShowInfo($"此存档有 {run.Players.Count} 人，超过本版支持的 {LanConnectConstants.DefaultMaxPlayers} 人，无法用此入口续局。");
                return;
            }

            EasyTierRoom? reusableRoom = remote ? EasyTierResumeLobby.SelectReusableRoom(previousRoom,
                EasyTierResumeLobby.ForCheckpoint(run, SaveManager.Instance.CurrentProfileId), renewRoom) : null;
            EasyTierRoom? room = remote ? reusableRoom ?? EasyTierRoom.Create() : null;
            if (room is not null)
            {
                NSubmenu? from = stack.Peek();
                progress?.Set(EasyTierConnectProgress.Stage.HostLocal);
                startingRemote = true;
                lease = await EasyTierSession.StartAsync(room, host: true,
                    quickReload: previousRoom is not null && checkpoint is not null, progress: progress);
                startingRemote = false;
                if (!GodotObject.IsInstanceValid(stack) || !stack.IsInsideTree()
                    || !ReferenceEquals(stack.Peek(), from))
                {
                    EasyTierSession.Stop(lease);
                    return;
                }
            }

            progress?.Set(EasyTierConnectProgress.Stage.HostLobby);
            netService = TryStartLanHost();
            if (netService is null)
            {
                EasyTierSession.Stop(lease);
                return;
            }
            if (lease is not null) EasyTierSession.AttachGameService(lease, netService);
            PushLoadedRunHostScreen(stack, netService, run);

            if (room is not null)
            {
                progress?.Finish(EasyTierConnectProgress.Stage.HostReady);
                EasyTierDiagnostics.Note(lease?.Diagnostic, "game.host.lobby_ready");
                EasyTierDiagnostics.Boundary(reusableRoom is not null ? "game.room.host.reused" : "game.room.host.new");
                EasyTierResumeLobby.RememberHostedRoom(room, run, SaveManager.Instance.CurrentProfileId);
                if (stack.Peek() is { } loaded)
                {
                    EasyTierSteamInvites.BindResume(room, loaded, netService);
                    if (autoReady && EasyTierResumeLobby.GetLobby(loaded) is not null)
                    {
                        EasyTierResumeLobby.ArmHost(loaded, netService);
                        return;
                    }
                }
                EasyTierUi.ShowRoomCode(room, continuing: true, sameCode: reusableRoom is not null, renewed: renewRoom);
                return;
            }
            LanConnectPopupUtil.ShowEndpointOptions(
                "LAN 联机检查点已载入。把下面任一可达地址发给原队友：",
                LanConnectNetUtil.GetLanAddressCandidates(),
                "请原队友通过内网地址重新加入，全部就绪后继续。");
        }
        catch (OperationCanceledException)
        {
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
        }
        catch (Exception ex) when (remote && (ex is EasyTierNodesNotConfiguredException or InvalidOperationException
            || (startingRemote && ex is System.IO.IOException or System.Net.Sockets.SocketException or TimeoutException or System.Net.WebSockets.WebSocketException)))
        {
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
            progress?.Finish(EasyTierConnectProgress.Stage.HostFailed);
            if (netService?.IsConnected == true) netService.Disconnect(NetError.Quit, now: true);
            MegaCrit.Sts2.Core.Logging.Log.Warn($"sts2_lan_connect remote resume failed: {ex.GetType().Name}");
            EasyTierUi.ShowFailure(ex);
        }
        catch (Exception ex)
        {
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
            progress?.Finish(EasyTierConnectProgress.Stage.HostFailed);
            if (netService?.IsConnected == true) netService.Disconnect(NetError.Quit, now: true);
            MegaCrit.Sts2.Core.Logging.Log.Warn($"sts2_lan_connect resume failed: {ex.GetType().Name}");
            LanConnectPopupUtil.ShowInfo("未能打开续局大厅。你的存档仍可从多人菜单继续。");
        }
        finally
        {
            if (GodotObject.IsInstanceValid(loadingOverlay)) loadingOverlay.Visible = false;
        }
    }

    private static NetHostGameService? TryStartLanHost()
    {
        NetHostGameService netService = new(PeerVersionInfo.LocalDefault());
        NetErrorInfo? error = netService.StartENetHost(LanConnectConstants.DefaultPort, LanConnectConstants.DefaultMaxPlayers);
        if (!error.HasValue)
        {
            LanExpandedLobby.RegisterHost(netService);
            return netService;
        }

        NErrorPopup? popup = NErrorPopup.Create(error.Value);
        if (popup != null)
        {
            NModalContainer.Instance?.Add(popup);
        }

        return null;
    }

    private static void PushNewRunHostScreen(GameMode gameMode, NSubmenuStack stack, NetHostGameService netService)
    {
        switch (gameMode)
        {
            case GameMode.Standard:
            {
                NCharacterSelectScreen submenu = stack.GetSubmenuType<NCharacterSelectScreen>();
                submenu.InitializeMultiplayerAsHost(netService, LanConnectConstants.DefaultMaxPlayers);
                stack.Push(submenu);
                break;
            }
            case GameMode.Dread:
            {
                NDreadScreen submenu = stack.GetSubmenuType<NDreadScreen>();
                submenu.InitializeMultiplayerAsHost(netService, LanConnectConstants.DefaultMaxPlayers);
                stack.Push(submenu);
                break;
            }
            case GameMode.Daily:
            {
                NDailyRunScreen submenu = stack.GetSubmenuType<NDailyRunScreen>();
                submenu.InitializeMultiplayerAsHost(netService);
                stack.Push(submenu);
                break;
            }
            default:
            {
                NCustomRunScreen submenu = stack.GetSubmenuType<NCustomRunScreen>();
                submenu.InitializeMultiplayerAsHost(netService, LanConnectConstants.DefaultMaxPlayers);
                stack.Push(submenu);
                break;
            }
        }
    }

    private static void PushLoadedRunHostScreen(NSubmenuStack stack, NetHostGameService netService, SerializableRun run)
    {
        if (run.IsCustomGame || run.Modifiers.Count > 0 || run.DailyTime.HasValue)
        {
            if (run.DailyTime.HasValue)
            {
                NDailyRunLoadScreen dailyLoadScreen = stack.GetSubmenuType<NDailyRunLoadScreen>();
                dailyLoadScreen.InitializeAsHost(netService, run);
                stack.Push(dailyLoadScreen);
                return;
            }

            NCustomRunLoadScreen customLoadScreen = stack.GetSubmenuType<NCustomRunLoadScreen>();
            customLoadScreen.InitializeAsHost(netService, run);
            stack.Push(customLoadScreen);
            return;
        }

        NMultiplayerLoadGameScreen standardLoadScreen = stack.GetSubmenuType<NMultiplayerLoadGameScreen>();
        standardLoadScreen.InitializeAsHost(netService, run);
        stack.Push(standardLoadScreen);
    }
}
