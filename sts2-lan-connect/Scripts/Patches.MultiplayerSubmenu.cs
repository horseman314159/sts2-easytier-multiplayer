using System;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Platform.Steam;
using MegaCrit.Sts2.Core.Saves.Managers;
using Steamworks;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.addons.mega_text;

namespace Sts2LanConnect.Scripts;

internal static class MultiplayerSubmenuPatches
{
    private const int DuplicateWithoutSignals = 14;
    private const string HookedMetaKey = "sts2_lan_connect_multiplayer_hooks";
    private static readonly FieldInfo? LoadingOverlayField = typeof(NMultiplayerSubmenu).GetField("_loadingOverlay", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? HostButtonField = typeof(NMultiplayerSubmenu).GetField("_hostButton", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? LoadButtonField = typeof(NMultiplayerSubmenu).GetField("_loadButton", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? StackField = typeof(NSubmenu).GetField("_stack", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo? RunSaveManagerField = typeof(SaveManager).GetField(
        "_runSaveManager", BindingFlags.Instance | BindingFlags.NonPublic);
    private static AcceptDialog? _resumeDialog;
    private static AcceptDialog? _modeDialog;

    internal static void InstallNativeLoadGuard()
    {
        try
        {
            var startLoad = AccessTools.Method(typeof(NMultiplayerSubmenu), "StartLoad", new[] { typeof(NButton) });
            if (RunSaveManagerField is null || startLoad is null) return;
            new Harmony("sts2_lan_connect.native_load_guard").Patch(startLoad,
                prefix: new HarmonyMethod(typeof(MultiplayerSubmenuPatches), nameof(GuideWrongSteamLoad)));
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect native load hint unavailable: {ex.GetType().Name}");
        }
    }

    // Native Steam load validates a Steam ID. LAN/ENet saves instead use the
    // reserved local host ID, independent of the number of original guests.
    internal static bool IsLanRosterForSteamLoad(IEnumerable<ulong> ids, ulong steamLocal)
    {
        ulong[] roster = ids.ToArray();
        return steamLocal > LanConnectConstants.LanHostNetId
            && roster.Count(p => p == LanConnectConstants.LanHostNetId) == 1
            && !roster.Contains(steamLocal) && !roster.Contains(0UL)
            && roster.Distinct().Count() == roster.Length;
    }

    private static bool GuideWrongSteamLoad()
    {
        try
        {
            if (!SteamInitializer.Initialized || !SaveManager.Instance.HasMultiplayerRunSave
                || RunSaveManagerField?.GetValue(SaveManager.Instance) is not RunSaveManager saves)
                return true;
            var result = saves.LoadMultiplayerRunSave();
            if (!result.Success || result.SaveData?.Players is not { } players
                || !IsLanRosterForSteamLoad(players.Select(p => p.NetId), SteamUser.GetSteamID().m_SteamID))
                return true;
            LanConnectPopupUtil.ShowInfo("这是 LAN / EasyTier 多人存档，不适用原版 Steam 读档。请原房主选择「继续远程联机」或「局域网继续」。");
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect native load hint failed: {ex.GetType().Name}");
            return true;
        }
    }

    // Basic file presence is independent of the native Steam button. Only the
    // existing LAN host flow validates the save after the player selects Continue.
    internal static bool CanUseRemoteSlot(bool active, bool hasSave, bool nativeHostEnabled)
        => active || hasSave || nativeHostEnabled;

    internal static void ScheduleEnsureLanCreateButton(NMultiplayerSubmenu submenu, string source)
    {
        if (!GodotObject.IsInstanceValid(submenu))
        {
            return;
        }

        if (!submenu.HasMeta(HookedMetaKey))
        {
            submenu.SetMeta(HookedMetaKey, true);
            submenu.Connect(Node.SignalName.TreeEntered, Callable.From(() => QueueEnsureLanCreateButton(submenu, "tree_entered")));
            submenu.Connect(Node.SignalName.Ready, Callable.From(() => QueueEnsureLanCreateButton(submenu, "ready")));
            submenu.Connect(CanvasItem.SignalName.VisibilityChanged, Callable.From(() => QueueEnsureLanCreateButton(submenu, "visibility_changed")));
        }

        Callable.From(() => TryEnsureLanCreateButton(submenu, source)).CallDeferred();
    }

    private static void QueueEnsureLanCreateButton(NMultiplayerSubmenu submenu, string source)
    {
        Callable.From(() => TryEnsureLanCreateButton(submenu, source)).CallDeferred();
    }

    private static void TryEnsureLanCreateButton(NMultiplayerSubmenu submenu, string source)
    {
        if (!GodotObject.IsInstanceValid(submenu) || !submenu.IsInsideTree() || !submenu.IsNodeReady())
        {
            return;
        }

        bool hadCreateButton = FindLanCreateButton(submenu) != null;
        bool hadContinueButton = FindLanContinueButton(submenu) != null;
        EnsureLanButtons(submenu);
        EnsurePlayerNameControls(submenu);
        if ((!hadCreateButton && FindLanCreateButton(submenu) != null) || (!hadContinueButton && FindLanContinueButton(submenu) != null))
        {
            NSubmenuButton? hostButton = ResolveButton(submenu, HostButtonField, "ButtonContainer/HostButton");
            Node? parent = hostButton?.GetParent();
            Log.Info($"sts2_lan_connect injected LAN multiplayer buttons via {source}; hostButton={hostButton?.GetPath().ToString() ?? "<null>"}, parentType={parent?.GetType().FullName ?? "<null>"}");
        }
    }

    internal static void EnsureLanButtons(NMultiplayerSubmenu submenu)
    {
        try
        {
            NSubmenuButton? hostButton = ResolveButton(submenu, HostButtonField, "ButtonContainer/HostButton");
            NSubmenuButton? loadButton = ResolveButton(submenu, LoadButtonField, "ButtonContainer/LoadButton");
            if (hostButton == null || loadButton == null)
            {
                Log.Error($"sts2_lan_connect failed to resolve multiplayer submenu buttons. hostNull={hostButton == null} loadNull={loadButton == null}");
                return;
            }

            NSubmenuButton? lanButton = FindLanCreateButton(submenu);
            if (lanButton == null)
            {
                Node parent = hostButton.GetParent();
                lanButton = hostButton.Duplicate(DuplicateWithoutSignals) as NSubmenuButton;
                if (lanButton == null)
                {
                    Log.Error("sts2_lan_connect failed to duplicate HostButton for LAN create button.");
                    return;
                }

                lanButton.Name = LanConnectConstants.MultiplayerLanCreateButtonName;
                ConfigureLanCreateButton(lanButton);
                lanButton.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => OnLanCreatePressed(submenu)));
                parent.AddChild(lanButton);
                parent.MoveChild(lanButton, hostButton.GetIndex() + 1);
            }

            lanButton.Visible = hostButton.Visible;
            lanButton.SetEnabled(hostButton.IsEnabled);
            EnsureRemoteButtons(submenu, hostButton);

            NSubmenuButton? lanContinueButton = FindLanContinueButton(submenu);
            if (lanContinueButton == null)
            {
                Node parent = loadButton.GetParent();
                lanContinueButton = loadButton.Duplicate(DuplicateWithoutSignals) as NSubmenuButton;
                if (lanContinueButton == null)
                {
                    Log.Error("sts2_lan_connect failed to duplicate LoadButton for LAN continue button.");
                    return;
                }

                lanContinueButton.Name = LanConnectConstants.MultiplayerLanContinueButtonName;
                ConfigureLanContinueButton(lanContinueButton);
                lanContinueButton.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => OnLanContinuePressed(submenu)));
                parent.AddChild(lanContinueButton);
                parent.MoveChild(lanContinueButton, loadButton.GetIndex() + 1);
            }

            bool hasSave = SaveManager.Instance.HasMultiplayerRunSave;
            lanContinueButton.Visible = hasSave;
            lanContinueButton.SetEnabled(hasSave);
        }
        catch (Exception ex)
        {
            Log.Error($"sts2_lan_connect failed to inject LAN multiplayer buttons: {ex}");
        }
    }

    private static void EnsureRemoteButtons(NMultiplayerSubmenu submenu, NSubmenuButton hostButton)
    {
        Node parent = hostButton.GetParent();
        NSubmenuButton? remote = parent.GetNodeOrNull<NSubmenuButton>("EasyTierHostButton");
        if (remote is null && hostButton.Duplicate(DuplicateWithoutSignals) is NSubmenuButton button)
        {
            remote = button;
            remote.Name = "EasyTierHostButton";
            remote.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ =>
            {
                if (!EasyTierSession.IsRunning)
                {
                    if (SaveManager.Instance.HasMultiplayerRunSave) ChooseRemoteResume(submenu);
                    else ChooseRemoteMode(submenu);
                    return;
                }

                EasyTierSteamInvites.ClearHost();
                bool stopped = EasyTierSession.DisconnectAndStop();
                EnsureRemoteButtons(submenu, hostButton);
                if (!stopped)
                    LanConnectPopupUtil.ShowInfo("正在关闭本机的 EasyTier 联机服务。关闭后可重新创建远程房间。");
            }));
            parent.AddChild(remote);
            parent.MoveChild(remote, hostButton.GetIndex() + 2);
        }
        if (remote is null) return;

        // Reuse the reachable remote-host slot. A separate standard Godot Button at the end
        // of the native game's list is easy to miss and may be outside the focus/visible area.
        const string runningMetaKey = "sts2_easytier_remote_active";
        bool active = EasyTierSession.IsRunning;
        bool continuing = SaveManager.Instance.HasMultiplayerRunSave;
        int state = active ? 2 : continuing ? 1 : 0;
        if (!remote.HasMeta(runningMetaKey) || remote.GetMeta(runningMetaKey).AsInt32() != state)
        {
            remote.SetMeta(runningMetaKey, state);
            remote.GetNode<MegaLabel>("%Title").SetTextAutoSize(active ? "断开远程联机" : continuing ? "继续远程联机" : "创建远程房间");
            remote.GetNode<MegaRichTextLabel>("%Description").Text = active
                ? "关闭本 MOD 启动的 EasyTier 网络。若仍在远程房间内，也会退出房间。"
                : continuing ? "通过 EasyTier 继续已有的多人存档，仅原队友可加入。"
                    : "用 EasyTier 创建标准或恐惧房间，通过 Steam 好友列表或房间码加入。";
        }
        remote.Visible = active || hostButton.Visible || continuing;
        remote.SetEnabled(CanUseRemoteSlot(active, continuing, hostButton.IsEnabled));
    }

    private static void ChooseRemoteResume(NMultiplayerSubmenu submenu)
    {
        bool hasHost = EasyTierRememberedRooms.Current.Host is not null;
        bool vaultLocked = !hasHost && EasyTierRoomStore.HasVault && EasyTierRememberedRooms.PersistenceLocked;
        if (!hasHost && !vaultLocked)
        {
            OnLanContinuePressed(submenu, remote: true);
            return;
        }
        if (GodotObject.IsInstanceValid(_resumeDialog) || Engine.GetMainLoop() is not SceneTree tree || !GodotObject.IsInstanceValid(submenu)) return;
        var dialog = new AcceptDialog
        {
            Title = "继续远程联机",
            DialogText = vaultLocked
                ? "本机已加密保存之前的房间码，当前尚未解锁。\n如需沿用原房间码，请先前往「EasyTier 节点设置」输入口令并保存以解锁；也可以直接换新房间码续局，不改变存档和原玩家名单。"
                : "通常复用原房间码。如果原队友连上中继却找不到房主路由，可以换新房间码，只重建 EasyTier 网络，不改变存档和原玩家名单。",
            DialogAutowrap = true,
            OkButtonText = "取消"
        };
        _resumeDialog = dialog;
        void Close()
        {
            if (ReferenceEquals(_resumeDialog, dialog)) _resumeDialog = null;
            dialog.QueueFree();
        }
        void Resume(bool renew)
        {
            Close();
            if (GodotObject.IsInstanceValid(submenu) && submenu.IsVisibleInTree()
                && !EasyTierSession.IsRunning && SaveManager.Instance.HasMultiplayerRunSave)
                TaskHelper.RunSafely(ContinueAsync(submenu, remote: true, renewRoom: renew));
        }
        if (vaultLocked)
        {
            dialog.AddButton("打开节点设置解锁", true, "unlock").Pressed += () =>
            {
                Close();
                EasyTierNodeSettings.Show();
            };
            dialog.AddButton("换新房间码续局", false, "renew").Pressed += () => Resume(true);
        }
        else
        {
            dialog.AddButton("用原房间码续局", true, "reuse").Pressed += () => Resume(false);
            dialog.AddButton("换新房间码续局", false, "renew").Pressed += () => Resume(true);
        }
        dialog.Confirmed += Close;
        dialog.Canceled += Close;
        dialog.CloseRequested += Close;
        tree.Root.AddChild(dialog);
        EasyTierOverlayFont.Apply(dialog);
        dialog.PopupCentered(new Vector2I(540, 0));
    }

    private static void ChooseRemoteMode(NMultiplayerSubmenu submenu)
    {
        if (GodotObject.IsInstanceValid(_modeDialog) || Engine.GetMainLoop() is not SceneTree tree || !GodotObject.IsInstanceValid(submenu)) return;
        bool unlocked = LanConnectHostFlow.DreadUnlocked();
        var dialog = new AcceptDialog
        {
            Title = "创建远程房间",
            DialogText = unlocked ? "选择 EasyTier 房间的游戏模式。" : "恐惧模式尚未在当前存档解锁。",
            DialogAutowrap = true,
            OkButtonText = "取消"
        };
        _modeDialog = dialog;
        void Close()
        {
            if (ReferenceEquals(_modeDialog, dialog)) _modeDialog = null;
            dialog.QueueFree();
        }
        void Create(GameMode mode)
        {
            Close();
            if (GodotObject.IsInstanceValid(submenu) && submenu.IsVisibleInTree() && !EasyTierSession.IsRunning)
                OnLanCreatePressed(submenu, remote: true, mode: mode);
        }
        dialog.AddButton("标准房间", true, "normal").Pressed += () => Create(GameMode.Standard);
        var dread = dialog.AddButton("恐惧房间", false, "dread");
        dread.Disabled = !unlocked;
        dread.Pressed += () => Create(GameMode.Dread);
        dialog.Confirmed += Close;
        dialog.Canceled += Close;
        dialog.CloseRequested += Close;
        tree.Root.AddChild(dialog);
        EasyTierOverlayFont.Apply(dialog);
        dialog.PopupCentered(new Vector2I(430, 0));
    }

    private static void OnLanCreatePressed(NMultiplayerSubmenu submenu, bool remote = false,
        GameMode mode = GameMode.Standard)
    {
        SaveCurrentPlayerName(submenu);

        Control? loadingOverlay = LoadingOverlayField?.GetValue(submenu) as Control;
        NSubmenuStack? stack = StackField?.GetValue(submenu) as NSubmenuStack;
        if (loadingOverlay == null || stack == null)
        {
            Log.Error($"sts2_lan_connect could not resolve top-level host flow dependencies. loadingOverlayNull={loadingOverlay == null} stackNull={stack == null}");
            LanConnectPopupUtil.ShowInfo("未能启动 LAN Host：页面上下文未就绪，请重新打开多人页面后再试。");
            return;
        }

        TaskHelper.RunSafely(LanConnectHostFlow.StartLanHostAsync(mode, loadingOverlay, stack, remote));
    }

    private static void OnLanContinuePressed(NMultiplayerSubmenu submenu, bool remote = false) =>
        TaskHelper.RunSafely(ContinueAsync(submenu, remote));

    internal static Task ContinueAsync(NMultiplayerSubmenu submenu, bool remote,
        EasyTierRoom? previousRoom = null, SerializableRun? checkpoint = null, bool autoReady = false,
        bool renewRoom = false)
    {
        if (checkpoint is null) SaveCurrentPlayerName(submenu);

        Control? loadingOverlay = LoadingOverlayField?.GetValue(submenu) as Control;
        NSubmenuStack? stack = StackField?.GetValue(submenu) as NSubmenuStack;
        if (loadingOverlay == null || stack == null)
        {
            LanConnectPopupUtil.ShowInfo("多人页面未就绪，请重新打开后选择继续。");
            return Task.CompletedTask;
        }

        return LanConnectHostFlow.StartLanContinueAsync(loadingOverlay, stack, remote, previousRoom, checkpoint, autoReady, renewRoom);
    }

    private static void ConfigureLanCreateButton(NSubmenuButton button)
    {
        MegaLabel title = button.GetNode<MegaLabel>("%Title");
        MegaRichTextLabel description = button.GetNode<MegaRichTextLabel>("%Description");
        title.SetTextAutoSize("局域网创建");
        description.Text = "创建一个局域网房间，安装本 MOD 的玩家可通过内网 IP 直连。";
    }

    private static void ConfigureLanContinueButton(NSubmenuButton button)
    {
        MegaLabel title = button.GetNode<MegaLabel>("%Title");
        MegaRichTextLabel description = button.GetNode<MegaRichTextLabel>("%Description");
        title.SetTextAutoSize("局域网继续");
        description.Text = "继续已保存的局域网多人存档。仅原房间成员可重新加入。";
    }

    private static void EnsurePlayerNameControls(NMultiplayerSubmenu submenu)
    {
        if (FindPlayerNameContainer(submenu) != null)
        {
            RefreshStoredPlayerName(submenu);
            return;
        }

        NSubmenuButton? hostButton = ResolveButton(submenu, HostButtonField, "ButtonContainer/HostButton");
        Control? buttonContainer = hostButton?.GetParent<Control>();
        Control? parent = buttonContainer?.GetParent<Control>();
        if (buttonContainer == null || parent == null)
        {
            return;
        }

        VBoxContainer container = new()
        {
            Name = LanConnectConstants.PlayerNameContainerName,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkBegin
        };

        Label title = new()
        {
            Text = "联机昵称（可选）",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };

        NMegaLineEdit input = new()
        {
            Name = LanConnectConstants.PlayerNameInputName,
            PlaceholderText = "留空则使用默认 LAN 名称",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Text = LanConnectConfig.PreferredPlayerName
        };

        input.Connect(LineEdit.SignalName.TextSubmitted, Callable.From<string>(_ => SaveCurrentPlayerName(submenu)));
        input.Connect(Control.SignalName.FocusExited, Callable.From(() => SaveCurrentPlayerName(submenu)));

        HBoxContainer heading = new() { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        heading.AddChild(title);
        heading.AddChild(EasyTierSettingsEntrypoints.MakeButton());
        container.AddChild(heading);
        container.AddChild(input);

        parent.AddChild(container);
        parent.MoveChild(container, buttonContainer.GetIndex() + 1);
    }

    private static void RefreshStoredPlayerName(NMultiplayerSubmenu submenu)
    {
        NMegaLineEdit? input = FindPlayerNameInput(submenu);
        if (input == null || input.HasFocus())
        {
            return;
        }

        string preferredName = LanConnectConfig.PreferredPlayerName;
        if (!string.Equals(input.Text, preferredName, StringComparison.Ordinal))
        {
            input.Text = preferredName;
        }
    }

    private static NSubmenuButton? FindLanCreateButton(NMultiplayerSubmenu submenu)
    {
        return submenu.FindChild(LanConnectConstants.MultiplayerLanCreateButtonName, recursive: true, owned: false) as NSubmenuButton;
    }

    private static NSubmenuButton? FindLanContinueButton(NMultiplayerSubmenu submenu)
    {
        return submenu.FindChild(LanConnectConstants.MultiplayerLanContinueButtonName, recursive: true, owned: false) as NSubmenuButton;
    }

    private static Control? FindPlayerNameContainer(NMultiplayerSubmenu submenu)
    {
        return submenu.FindChild(LanConnectConstants.PlayerNameContainerName, recursive: true, owned: false) as Control;
    }

    private static NMegaLineEdit? FindPlayerNameInput(NMultiplayerSubmenu submenu)
    {
        return submenu.FindChild(LanConnectConstants.PlayerNameInputName, recursive: true, owned: false) as NMegaLineEdit;
    }

    private static void SaveCurrentPlayerName(NMultiplayerSubmenu submenu)
    {
        NMegaLineEdit? input = FindPlayerNameInput(submenu);
        if (input == null)
        {
            return;
        }

        LanConnectConfig.PreferredPlayerName = input.Text;
        if (!string.Equals(input.Text, LanConnectConfig.PreferredPlayerName, StringComparison.Ordinal))
        {
            input.Text = LanConnectConfig.PreferredPlayerName;
        }
    }

    private static NSubmenuButton? ResolveButton(NMultiplayerSubmenu submenu, FieldInfo? field, string fallbackPath)
    {
        return field?.GetValue(submenu) as NSubmenuButton ?? submenu.GetNodeOrNull<NSubmenuButton>(fallbackPath);
    }
}
