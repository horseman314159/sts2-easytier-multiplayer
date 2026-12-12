using System;
using System.IO;
using System.Net.Sockets;
using System.Net.WebSockets;
using Godot;
using Steamworks;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierUi
{
    internal static void ShowRoomCode(EasyTierRoom room, bool continuing = false, bool sameCode = false, bool dread = false, bool renewed = false)
    {
        if (Engine.GetMainLoop() is not SceneTree tree) return;
        AcceptDialog dialog = new()
        {
            Title = continuing ? "远程续局大厅已启动" : dread ? "远程恐惧房间已启动" : "远程房间已启动",
            DialogText = continuing
                ? (sameCode ? "原队友可在「多人 → 加入」选择标记为「续局」的好友房间，或点「重进上次远程房间」。" : "请把本次房间码私下发给原队友一次。")
                  + (renewed ? "\n已更换远程网络，继续的仍是同一份存档。旧码不能加入这次大厅。" : "")
                  + $"\n房间核对号：{room.CheckTag()}（仅用于诊断，不要复制这个号码来加入）。"
                  + "\n请保持续局大厅打开，等待所有原队友加入并就绪。可见的 Steam 好友能从加入页请求续局；首次可由房主绑定原席位，之后同一 Steam 账号可直接续局。"
                : "Steam 好友可接受邀请自动加入。也可以私下分享房间码。\n远程房间开放期间请保持游戏运行。",
            DialogAutowrap = true,
            OkButtonText = "关闭"
        };
        string fullCode = room.Encode();
        var fallback = new LineEdit { Editable = false, Visible = false, Text = fullCode };
        dialog.AddChild(fallback);
        Button copy = dialog.AddButton("复制完整房间码", false, "copy_room");
        Button reveal = dialog.AddButton("显示完整码", false, "reveal_room");
        void ShowFullCode()
        {
            fallback.Show();
            fallback.GrabFocus();
            fallback.SelectAll();
            reveal.Disabled = true;
            dialog.ResetSize();
        }
        copy.Pressed += () =>
        {
            DisplayServer.ClipboardSet(fullCode);
            if (DisplayServer.ClipboardGet() == fullCode)
                copy.Text = "已复制完整码";
            else
                ShowFullCode();
        };
        reveal.Pressed += ShowFullCode;
        if (!continuing && EasyTierSteamInvites.CanInvite)
        {
            Button invite = dialog.AddButton("邀请 Steam 好友", true, "invite_friend");
            invite.Pressed += ShowSteamFriends;
        }
        dialog.Confirmed += dialog.QueueFree;
        dialog.Canceled += dialog.QueueFree;
        dialog.CloseRequested += dialog.QueueFree;
        tree.Root.AddChild(dialog);
        EasyTierOverlayFont.Apply(dialog);
        dialog.PopupCentered(new Vector2I(460, 0));
    }

    internal static void ShowSteamFriends()
    {
        if (!EasyTierSteamInvites.CanInvite || Engine.GetMainLoop() is not SceneTree tree)
        {
            LanConnectPopupUtil.ShowInfo("Steam 或远程房间未就绪，可以用手动房间码。");
            return;
        }

        const EFriendFlags flags = EFriendFlags.k_EFriendFlagImmediate;
        var friends = new List<CSteamID>();
        OptionButton chooser = new() { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        for (int i = 0, count = SteamFriends.GetFriendCount(flags); i < count; i++)
        {
            CSteamID friend = SteamFriends.GetFriendByIndex(i, flags);
            if (!friend.IsValid()) continue;
            friends.Add(friend);
            chooser.AddItem(SteamFriends.GetFriendPersonaName(friend));
        }
        if (friends.Count == 0)
        {
            LanConnectPopupUtil.ShowInfo("未读到 Steam 好友列表，可以用手动房间码。");
            return;
        }

        chooser.Select(0);
        AcceptDialog picker = new()
        {
            Title = "邀请 Steam 好友", OkButtonText = "关闭", DialogAutowrap = true
        };
        VBoxContainer body = new() { CustomMinimumSize = new Vector2(380, 0) };
        Label result = new() { Text = "选择好友后再发送邀请。", AutowrapMode = TextServer.AutowrapMode.WordSmart };
        Button send = new() { Text = "发送 Steam 邀请" };
        body.AddChild(result);
        body.AddChild(chooser);
        body.AddChild(send);
        picker.AddChild(body);
        send.Pressed += () =>
        {
            int selected = chooser.Selected;
            if (selected < 0 || selected >= friends.Count) return;
            send.Disabled = true;
            result.Text = "正在准备邀请…";
            EasyTierSteamInvites.Invite(friends[selected], message =>
            {
                if (!GodotObject.IsInstanceValid(result) || !GodotObject.IsInstanceValid(send)) return;
                result.Text = message;
                send.Disabled = false;
            });
        };
        picker.Confirmed += picker.QueueFree;
        picker.Canceled += picker.QueueFree;
        picker.CloseRequested += picker.QueueFree;
        tree.Root.AddChild(picker);
        EasyTierOverlayFont.Apply(picker);
        picker.PopupCentered();
    }

    internal static string FormatFailureMessage(Exception error) => error switch
    {
        InvalidOperationException { Message: { Length: > 0 } message } when !string.IsNullOrWhiteSpace(message) => message,
        TimeoutException => "远程联机超时：未能及时连上中继节点或找到房主。请检查网络连接和「EasyTier 节点设置」后重试。",
        WebSocketException => "远程联机失败：WSS 中继握手或连接异常。请检查网络环境，或在「EasyTier 节点设置」中改选其他节点后重试。",
        SocketException => "远程联机失败：无法连接到已启用的中继节点。请检查网络连接、防火墙及「EasyTier 节点设置」后重试。",
        IOException => "远程联机失败：中继连接中断或未连上任何可用节点。请检查网络连接和「EasyTier 节点设置」后重试。",
        _ => "远程联机失败。请检查网络连接和「EasyTier 节点设置」，或稍后重试。"
    };

    internal static void ShowFailure(Exception error)
    {
        if (error is EasyTierNodesNotConfiguredException)
        {
            EasyTierNodeSettings.Show(forRemotePlay: true);
            return;
        }
        // Do not include raw socket URLs, hostnames, or room credentials in logs/UI.
        LanConnectPopupUtil.ShowInfo(FormatFailureMessage(error));
    }
}
