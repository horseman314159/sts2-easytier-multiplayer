using System;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

// Display-only: this never starts, retries, cancels or validates a network connection.
// A room's credential-bearing object is used only as an in-memory reference, never shown.
internal static class LanQuickReloadProgress
{
    private const int MaxConsecutiveErrors = 5;
    private const long RetryBackoffMs = 2_000;

    internal enum Stage
    {
        HostNotice, HostRestore, HostWait, HostFailed,
        GuestWait, GuestOpen, GuestFind, GuestHandshake, GuestRoster, GuestReady, GuestFailed
    }

    private sealed class Operation(EasyTierRoom room, bool host, Stage stage, long now)
    {
        internal EasyTierRoom Room { get; } = room;
        internal bool Host { get; } = host;
        internal long StartedAt { get; } = now;
        internal long ShowUntil = now + 120_000;
        internal Stage Current = stage;
    }

    private static Operation? _operation;
    private static PanelContainer? _panel;
    private static Label? _message;
    private static string _display = "";
    private static int _consecutiveErrors;
    private static long _retryAfter;
    private static bool _uiUnavailable;

    internal static void BeginHost(EasyTierRoom room) =>
        _operation = new(room, true, Stage.HostNotice, System.Environment.TickCount64);

    internal static void NoteHostRestoring(EasyTierRoom room)
    {
        if (Matches(room, true) is { } state) state.Current = Stage.HostRestore;
    }

    internal static void FinishHost(EasyTierRoom room, bool ready)
    {
        if (Matches(room, true) is { } state)
            Complete(state, ready ? Stage.HostWait : Stage.HostFailed, ready ? 90_000 : 6_000);
    }

    internal static void BeginGuest(EasyTierRoom room) =>
        _operation = new(room, false, Stage.GuestWait, System.Environment.TickCount64);

    internal static void BeginGuestAttempt(EasyTierRoom room)
    {
        if (Matches(room, false) is { } state && state.Current is not (Stage.GuestReady or Stage.GuestFailed))
            state.Current = Stage.GuestOpen;
    }

    internal static void NoteGuestRoute(EasyTierRoom room, bool localReady, bool enteringHandshake)
    {
        if (Matches(room, false) is not { } state) return;
        state.Current = NextGuestRouteStage(state.Current, localReady, enteringHandshake);
    }

    internal static Stage NextGuestRouteStage(Stage stage, bool localReady, bool enteringHandshake) =>
        stage switch
        {
            Stage.GuestOpen or Stage.GuestFind when enteringHandshake => Stage.GuestHandshake,
            Stage.GuestOpen when localReady => Stage.GuestFind,
            _ => stage
        };

    internal static bool IsGuestReconnecting(EasyTierRoom room) =>
        Matches(room, false) is { Current: Stage.GuestOpen or Stage.GuestFind or Stage.GuestHandshake };

    internal static void NoteGuestRoster(EasyTierRoom room)
    {
        if (Matches(room, false) is { Current: Stage.GuestHandshake } state)
            state.Current = Stage.GuestRoster;
    }

    internal static void NoteGuestReady(EasyTierRoom room)
    {
        if (Matches(room, false) is { Current: not (Stage.GuestReady or Stage.GuestFailed) } state)
            Complete(state, Stage.GuestReady, 5_000);
    }

    internal static void NoteGuestFailed(EasyTierRoom room)
    {
        if (Matches(room, false) is { Current: not (Stage.GuestReady or Stage.GuestFailed) } state)
            Complete(state, Stage.GuestFailed, 6_000);
    }

    internal static void DismissGuest(EasyTierRoom room)
    {
        if (Matches(room, false) is { Current: not (Stage.GuestReady or Stage.GuestFailed) })
            _operation = null;
    }

    private static Operation? Matches(EasyTierRoom room, bool host) =>
        _operation is { } state && state.Host == host && ReferenceEquals(room, state.Room) ? state : null;

    private static void Complete(Operation state, Stage stage, long visibleMs)
    {
        state.Current = stage;
        state.ShowUntil = System.Environment.TickCount64 + visibleMs;
    }

    internal static void Tick()
    {
        if (_uiUnavailable) return;
        long now = System.Environment.TickCount64;
        if (_consecutiveErrors > 0 && now < _retryAfter) return;
        try
        {
            TickCore(now);
            _consecutiveErrors = 0;
            _retryAfter = 0;
        }
        catch (Exception ex)
        {
            _consecutiveErrors++;
            _retryAfter = now + RetryBackoffMs;
            bool disabled = _consecutiveErrors >= MaxConsecutiveErrors;
            if (disabled) _uiUnavailable = true;
            // Never interfere with native reload or join.
            Log.Warn(disabled
                ? $"sts2_lan_connect quick reload progress disabled after {_consecutiveErrors} consecutive errors: {ex.GetType().Name}"
                : $"sts2_lan_connect quick reload progress error ({_consecutiveErrors}/{MaxConsecutiveErrors}), retrying in 2s: {ex.GetType().Name}");
        }
    }

    private static void TickCore(long now)
    {
        if (_operation is not { } state || now >= state.ShowUntil ||
            (state.Current == Stage.HostWait && (RunManager.Instance.IsInProgress || !EasyTierSession.IsRunning)))
        {
            _operation = null;
            if (GodotObject.IsInstanceValid(_panel)) _panel!.Hide();
            return;
        }

        if (!GodotObject.IsInstanceValid(_panel) || !GodotObject.IsInstanceValid(_message))
        {
            if (Engine.GetMainLoop() is not SceneTree tree) return;
            Build(tree);
        }

        long seconds = Math.Max(0, now - state.StartedAt) / 1000;
        string step = state.Current switch
        {
            Stage.HostNotice => "1/3", Stage.HostRestore => "2/3", Stage.HostWait => "3/3",
            Stage.GuestWait => "1/5", Stage.GuestOpen => "2/5", Stage.GuestFind => "3/5",
            Stage.GuestHandshake => "4/5", Stage.GuestRoster => "5/5", _ => ""
        };
        string status = step.Length == 0 ? TextFor(state.Current) : step + "  ·  " + TextFor(state.Current);
        if (state.Current is not (Stage.HostWait or Stage.HostFailed or Stage.GuestReady or Stage.GuestFailed))
            status += $"  ·  {seconds} 秒";
        if (_display != status) _message!.Text = _display = status;
        float width = Math.Clamp(_panel!.GetViewportRect().Size.X - 30, 200, 500);
        _panel.OffsetLeft = -width * .5f;
        _panel.OffsetRight = width * .5f;
        _panel.Show();
    }

    private static string TextFor(Stage stage) => stage switch
    {
        Stage.HostNotice => "正在通知原队友…",
        Stage.HostRestore => "正在退出旧对局并启动续局大厅…",
        Stage.HostWait => "续局大厅已就绪，等待原队友重连。",
        Stage.HostFailed => "未能自动打开续局大厅。",
        Stage.GuestWait => "等待房主打开续局大厅…",
        Stage.GuestOpen => "正在启动 EasyTier…",
        Stage.GuestFind => "EasyTier 已启动，正在查找续局房主…",
        Stage.GuestHandshake => "正在与续局房主连接并校验版本…",
        Stage.GuestRoster => "版本已校验，正在读取续局存档成员…",
        Stage.GuestReady => "已重连并准备。",
        Stage.GuestFailed => "未自动重连，可在多人菜单尝试重进上次房间。",
        _ => ""
    };

    private static void Build(SceneTree tree)
    {
        var layer = new CanvasLayer { Name = "Sts2LanQuickReloadProgressLayer", Layer = 60 };
        tree.Root.AddChild(layer);
        var panel = new PanelContainer
        {
            Name = "Sts2LanQuickReloadProgress", MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorLeft = .5f, AnchorRight = .5f, OffsetTop = 24, Visible = false
        };
        panel.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Panel());
        var text = new Label
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        panel.AddChild(text);
        layer.AddChild(panel);
        text.AddThemeFontOverride("font", EasyTierNetworkHud.CreateHudFont());
        _panel = panel;
        _message = text;
        _display = "";
    }
}
