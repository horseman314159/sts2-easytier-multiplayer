using Godot;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;

namespace Sts2LanConnect.Scripts;

internal sealed partial class LanChatPanel : PanelContainer
{
    private static readonly Vector2 ExpandedPanelSize = new(380f, 256f);
    private static readonly Vector2 CollapsedPanelSize = new(192f, 44f);
    private const float PanelMargin = 16f;
    // Dock button's 37px natural height plus a visual gap. Both overlays use
    // the same viewport-relative top margin, so UI scaling moves them together.
    internal const float GapFromNetworkDock = 49f;
    private const double TranscriptRefreshSeconds = 0.20d;
    // At a full log window, each old paragraph removal is a separate native
    // mutation. Batch a large rollover into one text replacement instead.
    private const int MaxIndividualEvictions = 24;
    // The native proceed button starts 316px above the bottom, plus its
    // 22px top decoration. Keep a small gap around the action column.
    private const float RunActionColumnWidth = 368f;
    private const float RunActionColumnHeight = 352f;

    private static StyleBoxFlat? _expandedFrame, _compactFrame;
    private static int _visibleTranscriptCount;
    internal static bool IsAnyTranscriptVisible => _visibleTranscriptCount > 0;

    private RichTextLabel? _transcript;
    private RichTextLabel? _combatLog;
    private Control? _chatPage;
    private Label? _titleLabel;
    private Button? _chatTab;
    private Button? _combatLogTab;
    private int _lastCombatLogVersion = -1;
    private IReadOnlyList<string>? _renderedLog;
    private IReadOnlyList<LanChatEntry>? _renderedChat;
    private Dictionary<ulong, string> _renderedNames = new();
    private bool _combatLogEnabled;
    private bool _collapsed = true;
    private Vector2? _savedPosition;
    private Godot.Timer? _transcriptTimer;
    private bool _transcriptCountedVisible;
    private Viewport? _layoutViewport;

    // Add the log only in the run, not to the setup lobbies. A surviving lobby
    // panel may be promoted in place when the run UI appears.
    internal void EnableCombatLog()
    {
        if (_combatLogEnabled)
            return;

        _combatLogEnabled = true;
        UpdateTabVisibility();
        if (IsNodeReady())
            ApplyLayout();
    }

    private void UpdateTabVisibility()
    {
        bool showTabs = _combatLogEnabled && !_collapsed;
        if (_chatTab != null)
            _chatTab.Visible = showTabs;
        if (_combatLogTab != null)
            _combatLogTab.Visible = showTabs;
    }
    private NMegaLineEdit? _input;
    private Control? _content;
    private Button? _toggleButton;
    private int _lastChatVersion = -1;
    private int _seenChatVersion = -1;
    private int _lastUnreadVersion = -1;
    private int _lastUnreadSeenVersion = -1;
    private int _lastProfileVersion = -1;
    private bool _isDragging;
    private Vector2 _dragPointerOffset;

    public override void _Ready()
    {
        Name = LanConnectConstants.ChatPanelName;
        ProcessMode = ProcessModeEnum.Always;
        MouseFilter = MouseFilterEnum.Stop;
        FocusMode = FocusModeEnum.None;
        AnchorLeft = 0f;
        AnchorTop = 0f;
        AnchorRight = 0f;
        AnchorBottom = 0f;
        _savedPosition = LanConnectConfig.ChatPanelPosition;
        _seenChatVersion = LanChatSync.Version;

        if (GetChildCount() == 0)
        {
            BuildUi();
        }

        _layoutViewport = GetViewport();
        _layoutViewport.SizeChanged += ApplyLayout;
        Resized += ApplyLayout;
        VisibilityChanged += UpdateTranscriptActivity;
        EasyTierNetworkHud.ChatObstacleChanged += ApplyLayout;
        SetProcess(false);
        ApplyCollapsedState(true);
        Callable.From(ApplyLayout).CallDeferred();
    }

    public override void _ExitTree()
    {
        if (GodotObject.IsInstanceValid(_layoutViewport))
            _layoutViewport!.SizeChanged -= ApplyLayout;
        EasyTierNetworkHud.ChatObstacleChanged -= ApplyLayout;
        Resized -= ApplyLayout;
        VisibilityChanged -= UpdateTranscriptActivity;
        SetTranscriptActivity(false);
        _transcriptTimer?.Stop();
        _layoutViewport = null;
    }

    // No per-frame work unless the player is physically dragging the header.
    public override void _Process(double delta)
    {
        if (!_isDragging)
            return;

        if (Input.IsMouseButtonPressed(MouseButton.Left))
            Position = ConstrainPosition(GetLocalMousePosition() + Position - _dragPointerOffset, GetViewportRect().Size);
        else
            FinishDrag();
    }

    private void RefreshVisibleTranscript()
    {
        if (!IsVisibleInTree())
            return;

        if (_collapsed)
        {
            UpdateUnreadTitle();
            return;
        }

        if (_combatLog?.IsVisibleInTree() == true)
        {
            RefreshCombatLog();
            UpdateUnreadTitle();
        }
        else
        {
            RefreshTranscript();
        }
    }

    private void UpdateUnreadTitle()
    {
        if (_titleLabel == null)
            return;

        int chatVersion = LanChatSync.Version;
        if (chatVersion == _lastUnreadVersion && _seenChatVersion == _lastUnreadSeenVersion)
            return;

        if (chatVersion < _seenChatVersion)
            _seenChatVersion = chatVersion;

        int unread = 0;
        if (chatVersion > _seenChatVersion)
        {
            int count = LanChatSync.GetEntriesSnapshot().Count;
            if (count == 0)
                _seenChatVersion = chatVersion;
            else
                unread = Math.Min(chatVersion - _seenChatVersion, count);
        }

        _lastUnreadVersion = chatVersion;
        _lastUnreadSeenVersion = _seenChatVersion;
        string text = unread > 0 ? $"联机聊天 ({Math.Min(unread, 99)}{(unread > 99 ? "+" : "")})" : "联机聊天";
        if (_titleLabel.Text != text)
            _titleLabel.Text = text;
    }

    private void BuildUi()
    {
        Theme = EasyTierOverlayStyle.Controls;
        VBoxContainer root = new()
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };

        HBoxContainer titleBar = new()
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseDefaultCursorShape = CursorShape.Move
        };
        titleBar.AddThemeConstantOverride("separation", 6);

        titleBar.Connect(Control.SignalName.GuiInput, Callable.From<InputEvent>(OnTitleBarGuiInput));

        _titleLabel = new Label
        {
            Text = "联机聊天",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = MouseFilterEnum.Ignore
        };

        ButtonGroup tabs = new();
        _chatTab = new Button
        {
            Text = "聊天",
            ToggleMode = true,
            ButtonGroup = tabs,
            ButtonPressed = true,
            FocusMode = FocusModeEnum.None,
            Visible = false
        };
        _combatLogTab = new Button
        {
            Text = "战斗日志",
            ToggleMode = true,
            ButtonGroup = tabs,
            FocusMode = FocusModeEnum.None,
            Visible = false
        };
        _chatTab.Pressed += () => ShowCombatLog(show: false);
        _combatLogTab.Pressed += () => ShowCombatLog(show: true);

        _transcript = new RichTextLabel
        {
            Name = LanConnectConstants.ChatTranscriptName,
            Text = "暂无聊天消息。",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            FitContent = false,
            Threaded = true,
            ScrollFollowing = true,
            SelectionEnabled = true,
            FocusMode = FocusModeEnum.None,
            BbcodeEnabled = false,
            CustomMinimumSize = new Vector2(0f, 136f)
        };

        _combatLog = new RichTextLabel
        {
            Name = "LanCombatLogTranscript",
            Text = "暂无战斗日志。\n这里记录本局游戏可观测到的战斗事件。",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            FitContent = false,
            Threaded = true,
            ScrollFollowing = true,
            SelectionEnabled = true,
            FocusMode = FocusModeEnum.None,
            BbcodeEnabled = false,
            Visible = false,
            CustomMinimumSize = new Vector2(0f, 136f)
        };

        HBoxContainer inputRow = new()
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        inputRow.AddThemeConstantOverride("separation", 6);

        _chatPage = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        _chatPage.AddThemeConstantOverride("separation", 6);

        _content = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        _content.AddThemeConstantOverride("separation", 6);

        _input = new NMegaLineEdit
        {
            Name = LanConnectConstants.ChatInputName,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MaxLength = LanConnectConstants.MaxChatMessageLength,
            PlaceholderText = "输入消息后按回车发送（Esc 失焦）"
        };

        Button sendButton = new()
        {
            Name = LanConnectConstants.ChatSendButtonName,
            Text = "发送",
            FocusMode = FocusModeEnum.None,
            CustomMinimumSize = new Vector2(88f, 0f)
        };

        _toggleButton = new Button
        {
            Text = "展开",
            FocusMode = FocusModeEnum.None,
            CustomMinimumSize = new Vector2(72f, 0f)
        };

        _input.Connect(LineEdit.SignalName.TextSubmitted, Callable.From<string>(_ => SubmitMessage()));
        _input.Connect(Control.SignalName.GuiInput, Callable.From<InputEvent>(OnInputGuiInput));
        sendButton.Connect(Button.SignalName.Pressed, Callable.From(SubmitMessage));
        _toggleButton.Connect(Button.SignalName.Pressed, Callable.From(ToggleCollapsed));

        titleBar.AddChild(_titleLabel);
        titleBar.AddChild(_chatTab);
        titleBar.AddChild(_combatLogTab);
        titleBar.AddChild(_toggleButton);
        inputRow.AddChild(_input);
        inputRow.AddChild(sendButton);
        _titleLabel.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
        foreach (var transcript in new[] { _transcript, _combatLog })
            transcript.AddThemeStyleboxOverride("normal",
                EasyTierOverlayStyle.Box(EasyTierOverlayStyle.Recess, EasyTierOverlayStyle.Hairline, 3, 6));
        _chatPage.AddChild(_transcript);
        _chatPage.AddChild(inputRow);
        _content.AddChild(EasyTierOverlayStyle.Divider());
        _content.AddChild(_chatPage);
        _content.AddChild(_combatLog);
        root.AddChild(titleBar);
        root.AddChild(_content);
        EasyTierOverlayFont.Apply(root);
        AddChild(root);
        _transcriptTimer = new Godot.Timer { WaitTime = TranscriptRefreshSeconds };
        _transcriptTimer.Timeout += RefreshVisibleTranscript;
        AddChild(_transcriptTimer);
    }

    private void OnInputGuiInput(InputEvent inputEvent)
    {
        if (inputEvent is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape } && _input != null)
        {
            _input.ReleaseFocus();
            _input.AcceptEvent();
        }
    }

    private void SubmitMessage()
    {
        if (_input == null)
        {
            return;
        }

        if (!LanChatSync.TrySendLocalMessage(_input.Text, out string error))
        {
            if (!string.IsNullOrWhiteSpace(error))
            {
                LanConnectPopupUtil.ShowInfo(error);
            }

            return;
        }

        _input.Text = string.Empty;
        _input.ReleaseFocus();
        RefreshTranscript();
    }

    private void OnTitleBarGuiInput(InputEvent inputEvent)
    {
        if (inputEvent is not InputEventMouseButton mouseButton || mouseButton.ButtonIndex != MouseButton.Left)
        {
            return;
        }

        if (mouseButton.Pressed)
        {
            _isDragging = true;
            SetProcess(true);
            _dragPointerOffset = GetLocalMousePosition();
            AcceptEvent();
        }
        else if (_isDragging)
        {
            FinishDrag();
            AcceptEvent();
        }
    }

    private void FinishDrag()
    {
        _isDragging = false;
        SetProcess(false);
        _savedPosition = Position;
        LanConnectConfig.SetChatPanelPosition(Position);
    }

    private void ToggleCollapsed() => ApplyCollapsedState(!_collapsed);

    private void ApplyCollapsedState(bool collapsed)
    {
        _collapsed = collapsed;
        AddThemeStyleboxOverride("panel", collapsed
            ? (_compactFrame ??= EasyTierOverlayStyle.Panel(4))
            : (_expandedFrame ??= EasyTierOverlayStyle.Panel(9)));
        if (_content != null)
            _content.Visible = !collapsed;
        if (collapsed)
            _input?.ReleaseFocus();
        if (_toggleButton != null)
            _toggleButton.Text = collapsed ? "展开" : "收起";

        UpdateTabVisibility();
        CustomMinimumSize = collapsed ? CollapsedPanelSize : ExpandedPanelSize;
        Size = CustomMinimumSize;
        ApplyLayout();
        UpdateTranscriptActivity();
        if (!collapsed)
            RefreshVisibleTranscript();
        else
            UpdateUnreadTitle();
    }

    private void UpdateTranscriptActivity()
    {
        bool visible = IsVisibleInTree();
        SetTranscriptActivity(!_collapsed && visible);
        if (_transcriptTimer == null)
            return;
        if (visible && _transcriptTimer.IsStopped())
            _transcriptTimer.Start();
        else if (!visible && !_transcriptTimer.IsStopped())
            _transcriptTimer.Stop();
    }

    private void SetTranscriptActivity(bool active)
    {
        if (_transcriptCountedVisible == active)
            return;

        _transcriptCountedVisible = active;
        if (active)
            _visibleTranscriptCount++;
        else
            _visibleTranscriptCount--;
    }

    private void ApplyLayout()
    {
        if (!GodotObject.IsInstanceValid(this) || !IsInsideTree() || GetViewport() is not { } viewport)
            return;

        Vector2 viewportSize = GetViewportRect().Size;
        // Align right with the F9 network button and grow downward when opened.
        // An explicitly dragged position remains the user's choice.
        Vector2 requested = _savedPosition ?? new Vector2(
            viewportSize.X - Size.X - PanelMargin, EasyTierNetworkHud.DefaultDockTop(viewportSize.Y) + GapFromNetworkDock);
        Vector2 placed = ConstrainPosition(requested, viewportSize);
        if (_savedPosition is null && EasyTierNetworkHud.ChatObstacle(viewport) is Rect2 global)
        {
            // Convert the overlay's viewport rectangle to this parent’s
            // coordinates. Dragging the HUD publishes only on release.
            var canvasToParent = GetTransform() * GetGlobalTransformWithCanvas().AffineInverse();
            var obstacle = new Rect2(canvasToParent * global.Position, canvasToParent * global.End - canvasToParent * global.Position).Abs();
            if (new Rect2(placed, Size).Intersects(obstacle))
            {
                const float gap = 8f;
                Vector2[] candidates =
                [
                    new(placed.X, obstacle.End.Y + gap),
                    new(obstacle.Position.X - Size.X - gap, placed.Y),
                    new(obstacle.End.X + gap, placed.Y)
                ];
                foreach (Vector2 candidate in candidates)
                {
                    Vector2 adjusted = ConstrainPosition(candidate, viewportSize);
                    if (new Rect2(adjusted, Size).Intersects(obstacle)) continue;
                    placed = adjusted;
                    break;
                }
            }
        }
        Position = placed;
    }

    private Vector2 ConstrainPosition(Vector2 requested, Vector2 viewport)
    {
        float maxX = Mathf.Max(PanelMargin, viewport.X - Size.X - PanelMargin);
        float x = Mathf.Clamp(requested.X, PanelMargin, maxX);
        float maxY = viewport.Y - Size.Y - PanelMargin;
        // Don't change a player's saved position. Constrain it only while
        // the panel is near the right-hand combat controls in the run.
        if (_combatLogEnabled && x + Size.X > viewport.X - RunActionColumnWidth)
        {
            float aboveActions = viewport.Y - Size.Y - RunActionColumnHeight;
            float leftOfActions = viewport.X - RunActionColumnWidth - Size.X;
            if (aboveActions < PanelMargin && leftOfActions >= PanelMargin)
                x = Mathf.Min(x, leftOfActions);
            else
                maxY = aboveActions;
        }
        return new Vector2(x, Mathf.Clamp(requested.Y, PanelMargin, Mathf.Max(PanelMargin, maxY)));
    }

    private void ShowCombatLog(bool show)
    {
        if (_chatPage == null || _combatLog == null)
            return;

        if (show)
            _input?.ReleaseFocus();
        _chatPage.Visible = !show;
        _combatLog.Visible = show;
        RefreshVisibleTranscript();
    }

    private void RefreshCombatLog()
    {
        int version = LanCombatLog.Version;
        // Text mutations stop/join Godot's existing layout task. Leave a
        // busy worker alone and coalesce any newer events at the next tick.
        if (_combatLog == null || _lastCombatLogVersion == version || !_combatLog.IsFinished())
            return;

        string[] entries = LanCombatLog.GetEntriesSnapshot();
        UpdateBuffer(_combatLog, _renderedLog, entries,
            "暂无战斗日志。\n这里记录本局游戏可观测到的战斗事件。", static line => line);
        _renderedLog = entries;
        _lastCombatLogVersion = version;
    }

    private void RefreshTranscript()
    {
        int chatVersion = LanChatSync.Version;
        int profileVersion = LanPlayerProfileRegistry.Version;
        _seenChatVersion = chatVersion;
        UpdateUnreadTitle();
        if (_transcript == null || (chatVersion == _lastChatVersion && profileVersion == _lastProfileVersion) ||
            !_transcript.IsFinished())
            return;

        IReadOnlyList<LanChatEntry> entries = LanChatSync.GetEntriesSnapshot();
        Dictionary<ulong, string> names = new();
        foreach (LanChatEntry entry in entries)
        {
            if (!names.ContainsKey(entry.SenderNetId))
                names.Add(entry.SenderNetId, LanPlayerProfileRegistry.Resolve(entry.SenderNetId));
        }

        bool nameChanged = _renderedNames.Any(pair =>
            names.TryGetValue(pair.Key, out string? currentName) && currentName != pair.Value);
        UpdateBuffer(_transcript, nameChanged ? null : _renderedChat, entries,
            "暂无聊天消息。", entry => $"{names[entry.SenderNetId]}: {entry.Text}");
        _renderedChat = entries;
        _renderedNames = names;
        _lastChatVersion = chatVersion;
        // Resolving a newly seen sender can advance the registry version itself.
        _lastProfileVersion = LanPlayerProfileRegistry.Version;
    }

    private static void UpdateBuffer<T>(RichTextLabel label, IReadOnlyList<T>? oldEntries,
        IReadOnlyList<T> entries, string placeholder, Func<T, string> format) where T : class
    {
        if (entries.Count == 0)
        {
            if (oldEntries == null || oldEntries.Count != 0)
                label.Text = placeholder;
            return;
        }

        int kept = oldEntries == null ? 0 : LanChatTranscriptWindow.SuffixInNewWindow(oldEntries, entries);
        int evicted = (oldEntries?.Count ?? 0) - kept;
        if (kept == 0 || evicted > MaxIndividualEvictions)
        {
            // Keep the entire retained history without repeatedly shifting
            // hundreds of native paragraphs under a large event burst.
            label.Clear();
            kept = 0;
        }
        else
        {
            for (int i = 0; i < evicted; ++i)
                label.RemoveParagraph(0, noInvalidate: i < evicted - 1 || kept < entries.Count);
        }

        if (kept == entries.Count)
            return;

        // Append plain text, not BBCode: chat can contain brackets. Each
        // snapshot entry is a paragraph so the oldest can be removed in place.
        string appended = string.Join('\n', entries.Skip(kept).Select(entry => format(entry)
            .Replace('\r', ' ').Replace('\n', ' ').Replace('\u2028', ' ').Replace('\u2029', ' ')));
        label.AddText(kept > 0 ? "\n" + appended : appended);
    }
}
