using System;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.addons.mega_text;

namespace Sts2LanConnect.Scripts;

internal static class LanQuickReload
{
    private const string ButtonName = "Sts2LanQuickReload";
    private static readonly MethodInfo? CloseToMenu = typeof(NPauseMenu).GetMethod("CloseToMenu",
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
    private static readonly FieldInfo? StartTime = typeof(RunManager).GetField("_startTime", BindingFlags.Instance | BindingFlags.NonPublic);
    private static bool _busy;
    private static ConfirmationDialog? _dialog;

    internal static void EnsurePauseButton(NPauseMenu menu)
    {
        if (!menu.IsInsideTree() || !menu.IsNodeReady() || !menu.IsVisibleInTree()
            || menu.GetNodeOrNull<Control>("%ButtonContainer") is not { } container) return;
        bool eligible = CloseToMenu?.ReturnType == typeof(Task) && StartTime?.FieldType == typeof(long)
            && ActiveHost() is not null && SaveManager.Instance.HasMultiplayerRunSave;
        var original = container.GetNodeOrNull<NPauseMenuButton>("SaveAndQuit");
        var button = container.GetNodeOrNull<NPauseMenuButton>(ButtonName);
        if (button is null && eligible
            && original is not null
            && original.Duplicate(14) is NPauseMenuButton created)
        {
            button = created;
            button.Name = ButtonName;
            button.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => Confirm(menu)));
            container.AddChild(button);
            container.MoveChild(button, original.GetIndex() + 1);
            button.GetNodeOrNull<MegaLabel>("Label")?.SetTextAutoSize("快速 SL");
            // The original menu uses explicit controller focus links.
            button.FocusNeighborTop = original.GetPath();
            Control? initialNext = original.GetNodeOrNull<Control>(original.FocusNeighborBottom);
            button.FocusNeighborBottom = initialNext is not null && !ReferenceEquals(initialNext, original) && !ReferenceEquals(initialNext, button)
                ? initialNext.GetPath()
                : original.FocusNeighborBottom;
            button.FocusNeighborLeft = button.GetPath();
            button.FocusNeighborRight = button.GetPath();
        }
        if (button is not null)
        {
            button.Visible = eligible && !_busy;
            if (original is not null)
            {
                original.FocusNeighborBottom = button.Visible ? button.GetPath() : button.FocusNeighborBottom;
                if (button.GetNodeOrNull<Control>(button.FocusNeighborBottom) is { } next
                    && !ReferenceEquals(next, original) && !ReferenceEquals(next, button))
                {
                    next.FocusNeighborTop = button.Visible ? button.GetPath() : original.GetPath();
                }
            }
        }
    }

    private static NetHostGameService? ActiveHost()
    {
        var manager = RunManager.Instance;
        return manager.IsInProgress && manager.ShouldSave && !manager.HasRunEnded && !manager.IsCleaningUp
            && manager.NetService is NetHostGameService { IsConnected: true } host
            && LanExpandedLobby.IsRegisteredHost(host) ? host : null;
    }

    private static void Confirm(NPauseMenu menu)
    {
        if (_busy || GodotObject.IsInstanceValid(_dialog) || ActiveHost() is not { } host
            || Engine.GetMainLoop() is not SceneTree tree) return;

        var dialog = new ConfirmationDialog
        {
            Title = "快速 SL",
            DialogText = "全队会离开当前战局，回到上一个原版自动存档点。此后尚未保存的进度会丢失。\nEasyTier 原队友会自动重连并准备；仍需原队伍全员到齐才能继续。",
            DialogAutowrap = true,
            OkButtonText = "重载存档",
            CancelButtonText = "取消"
        };
        _dialog = dialog;
        dialog.Confirmed += () =>
        {
            dialog.QueueFree();
            TaskHelper.RunSafely(ReloadAsync(menu, host));
        };
        dialog.Canceled += dialog.QueueFree;
        tree.Root.AddChild(dialog);
        EasyTierOverlayFont.Apply(dialog);
        dialog.PopupCentered(new Vector2I(520, 0));
        dialog.GetCancelButton().GrabFocus();
    }

    internal static bool IsCurrentCheckpoint(SerializableRun save, long start, string seed, IEnumerable<ulong> playerIds) =>
        save.StartTime == start && save.SerializableRng?.Seed == seed
        && save.Players.Select(player => player.NetId).Order().SequenceEqual(playerIds.Order());

    private static async Task ReloadAsync(NPauseMenu menu, NetHostGameService host)
    {
        if (_busy || !GodotObject.IsInstanceValid(menu) || !menu.IsVisibleInTree()
            || !ReferenceEquals(host, ActiveHost())) return;

        _busy = true;
        LanQuickReloadRejoin.HostNotice? notice = null;
        EasyTierRoom? room = null;
        bool restored = false;
        try
        {
            var manager = RunManager.Instance;
            var state = manager.DebugOnlyGetState();
            if (manager.IsChangingRooms || SaveManager.Instance.CurrentRunSaveTask is { IsCompletedSuccessfully: false } || state is null
                || StartTime?.GetValue(manager) is not long start || CloseToMenu is null)
            {
                LanConnectPopupUtil.ShowInfo("当前在切换房间或保存中，请等游戏稳定后再试。");
                return;
            }

            var result = SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(host.NetId);
            if (!result.Success || result.SaveData is not { } checkpoint
                || !IsCurrentCheckpoint(checkpoint, start, state.Rng.StringSeed, state.Players.Select(player => player.NetId)))
            {
                LanConnectPopupUtil.ShowInfo("未找到本局的有效存档。当前联机没有断开。");
                return;
            }

            room = EasyTierSession.GetRoomForService(host, host: true);
            if (room is not null)
            {
                LanQuickReloadProgress.BeginHost(room);
                notice = await LanQuickReloadRejoin.NotifyAsync(host, checkpoint.Players.Select(player => player.NetId));
                if (!GodotObject.IsInstanceValid(menu) || !ReferenceEquals(host, ActiveHost())
                    || !ReferenceEquals(room, EasyTierSession.GetRoomForService(host, host: true))
                    || manager.IsChangingRooms || SaveManager.Instance.CurrentRunSaveTask is { IsCompletedSuccessfully: false })
                {
                    LanConnectPopupUtil.ShowInfo("快速 SL 已取消：游戏状态已变化，请在稳定后重试。");
                    return;
                }
            }
            if (room is not null)
            {
                // Only a confirmed Quick SL can retain this exact service on its native Quit.
                // If arming is unavailable, the normal close/open path can still resume.
                EasyTierSession.TryArmQuickReload(host, room);
                LanQuickReloadProgress.NoteHostRestoring(room);
            }
            // Don't call SaveRun or mutate the checkpoint. Exit via the game's own pause-menu flow.
            await (Task)CloseToMenu.Invoke(menu, null)!;
            if (RunManager.Instance.IsInProgress || NGame.Instance?.MainMenu is not { } mainMenu
                || !GodotObject.IsInstanceValid(mainMenu) || !mainMenu.IsNodeReady()
                || mainMenu.SubmenuStack.Peek() is not null)
            {
                LanConnectPopupUtil.ShowInfo("未能自动打开续局大厅。请回到多人菜单手动继续。");
                return;
            }

            var submenu = mainMenu.SubmenuStack.GetSubmenuType<NMultiplayerSubmenu>();
            mainMenu.SubmenuStack.Push(submenu);
            await MultiplayerSubmenuPatches.ContinueAsync(submenu, room is not null, room, checkpoint, autoReady: notice is not null);
            restored = room is not null && GodotObject.IsInstanceValid(mainMenu)
                && EasyTierResumeLobby.GetLobby(mainMenu.SubmenuStack.Peek())?.NetService is NetHostGameService { IsConnected: true } resumedHost
                && ReferenceEquals(room, EasyTierSession.GetRoomForService(resumedHost, host: true));
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect quick reload failed: {ex.GetType().Name}");
            LanConnectPopupUtil.ShowInfo("快速 SL 未能打开续局大厅。可在多人菜单中手动选择继续。");
        }
        finally
        {
            // When native exit never happened, disarm the pending guest prompt.
            LanQuickReloadRejoin.Cancel(notice);
            if (room is not null)
            {
                // Cancels an unclaimed handoff, not the new native service once rebound.
                EasyTierSession.CancelQuickReload(host, room);
                LanQuickReloadProgress.FinishHost(room, restored);
            }
            _busy = false;
        }
    }
}
