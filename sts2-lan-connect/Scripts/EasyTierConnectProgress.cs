using System;
using System.Threading;
using Godot;
using MegaCrit.Sts2.Core.Logging;

namespace Sts2LanConnect.Scripts;

/// <summary>One lightweight progress overlay; the native join flow still owns validation and its own cancellation.</summary>
internal static partial class EasyTierConnectProgress
{
    private const int MaxConsecutiveErrors = 5;
    private const long RetryBackoffMs = 2_000;
    private static PanelContainer? _panel;
    private static Label? _message;
    private static Button? _cancelButton;
    private static int _consecutiveErrors;
    private static long _retryAfter;
    private static bool _unavailable;

    internal static void Tick()
    {
        if (_unavailable) return;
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
            if (disabled) _unavailable = true;
            Log.Warn(disabled
                ? $"sts2_lan_connect connect progress disabled after {_consecutiveErrors} consecutive errors: {ex.GetType().Name}"
                : $"sts2_lan_connect connect progress error ({_consecutiveErrors}/{MaxConsecutiveErrors}), retrying in 2s: {ex.GetType().Name}");
        }
    }

    private static void TickCore(long now)
    {
        if (_current is { } op)
        {
            op.CheckSource();
            if (op.IsVisible(now))
            {
                if (!GodotObject.IsInstanceValid(_panel) || !GodotObject.IsInstanceValid(_message)
                    || !GodotObject.IsInstanceValid(_cancelButton))
                {
                    if (Engine.GetMainLoop() is not SceneTree tree) return;
                    Build(tree);
                }
                string status = op.Text(now);
                if (_message!.Text != status) _message.Text = status;
                if (_cancelButton!.Visible != op.CanCancel) _cancelButton.Visible = op.CanCancel;
                float width = Math.Clamp(_panel!.GetViewportRect().Size.X - 24, 200, 550);
                _panel.OffsetLeft = -width / 2;
                _panel.OffsetRight = width / 2;
                _panel.Show();
                return;
            }
            if (!op.CanCancel) _current = null;
        }
        if (GodotObject.IsInstanceValid(_panel)) _panel!.Hide();
    }

    private static void Build(SceneTree tree)
    {
        var layer = new CanvasLayer { Name = "Sts2EasyTierConnectLayer", Layer = 60 };
        tree.Root.AddChild(layer);
        var panel = new PanelContainer
        {
            Name = "Sts2EasyTierConnectStatus", AnchorLeft = .5f, AnchorRight = .5f, OffsetTop = 24,
            MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false
        };
        panel.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Panel());
        var row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 8);
        var message = new Label
        {
            MouseFilter = Control.MouseFilterEnum.Ignore, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Center, AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        var cancel = new Button { Text = "取消", FocusMode = Control.FocusModeEnum.None, Visible = false };
        cancel.Pressed += () => _current?.Cancel();
        row.AddChild(message);
        row.AddChild(cancel);
        panel.AddChild(row);
        layer.AddChild(panel);
        EasyTierOverlayFont.Apply(panel);
        _panel = panel;
        _message = message;
        _cancelButton = cancel;
    }
}
