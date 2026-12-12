using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;

namespace Sts2LanConnect.Scripts;

internal sealed partial class EasyTierNetworkHud : CanvasLayer
{
    private static EasyTierNetworkHud? _placementHud;
    private Rect2? _chatObstacle;
    internal static event Action? ChatObstacleChanged;
    internal static Rect2? ChatObstacle(Viewport viewport) => _placementHud is { } hud &&
        IsInstanceValid(hud) && hud.IsInsideTree() && hud.GetViewport() == viewport ? hud._chatObstacle : null;

    private static readonly Color Ink = EasyTierOverlayStyle.Ink;
    private static readonly Color Muted = EasyTierOverlayStyle.Muted;
    private static readonly Color Teal = EasyTierOverlayStyle.Leaf;
    private static readonly Color Amber = new("#ffc67c");
    private const string Notes = "直连链路累计计数，含协议流量。— 表示未上报。好友昵称在本机查询。";
    private Font _hudFont = null!;
    private readonly Button[] _tabs = new Button[3];
    private Control _root = null!;
    private VBoxContainer _dock = null!;
    private Label _dragHandle = null!;
    private Vector2? _dockPlacement, _dockGrabOffset;
    private float _dockWidth;
    private Button _toggle = null!;
    private Button _invite = null!;
    private GridContainer? _detailGrid;
    private EasyTierTopologyViewport? _graphViewport;
    private readonly EasyTierGraphCamera _graphCamera = new();
    private static readonly Color Blue = EasyTierOverlayStyle.Blue;
    private static readonly Color Violet = EasyTierOverlayStyle.Violet;
    private PanelContainer _panel = null!;
    private Label _status = null!;
    private Label _recovery = null!;
    private Button _cancelRecovery = null!;
    private HBoxContainer _dockButtons = null!;
    private Label _hostQuality = null!;
    private Label _footer = null!;
    private ScrollContainer _scroll = null!;
    private VBoxContainer _body = null!;
    private readonly VBoxContainer[] _views = new VBoxContainer[3];
    private readonly string?[] _layouts = new string?[3];
    private readonly List<Action<IReadOnlyDictionary<uint, EasyTierHudPeer>>>[] _metricRefresh = [[], [], []];
    private EasyTierTopologyView? _graph;
    private double _paintAfter = -1;
    private EasyTierGameQuality? _paintedGameQuality;
    private EasyTierHudEndpoint? _source;
    private EasyTierHudEndpoint? _jobSource;
    private EasyTierHudSnapshot? _snapshot;
    private long? _snapshotAt;
    private Task<EasyTierHudSnapshot>? _job;
    private readonly EasyTierHudPollCadence _poll = new();
    private double _untilState;
    private bool _open, _stale;
    private string? _readFailureHint;
    private int _tab = 2;

    internal bool IsExpanded => _open && _source is not null;
    internal static Font CreateHudFont() => EasyTierOverlayFont.Regular;

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;
        Layer = 45;
        _hudFont = CreateHudFont();
        _root = new Control { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false,
            Theme = EasyTierOverlayStyle.Controls, TextureFilter = CanvasItem.TextureFilterEnum.Linear };
        AddChild(_root);
        _root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _dock = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _dock.AddThemeConstantOverride("separation", 6);
        _root.AddChild(_dock);

        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End, MouseFilter = Control.MouseFilterEnum.Ignore };
        _dockButtons = row;
        _toggle = Action("网络 · F9", Toggle);
        _invite = Action("邀请好友", EasyTierUi.ShowSteamFriends);
        _invite.Visible = false;
        row.AddChild(_invite);
        row.AddChild(_toggle);
        _dock.AddChild(row);
        _recovery = Text("", 16, Amber);
        _recovery.HorizontalAlignment = HorizontalAlignment.Right;
        _recovery.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _recovery.MouseFilter = Control.MouseFilterEnum.Ignore;
        _recovery.Visible = false;
        _dock.AddChild(_recovery);
        _cancelRecovery = Action("取消重连并离开对局", () => EasyTierRunRecovery.CancelGuestRecovery(_source));
        _cancelRecovery.FocusMode = Control.FocusModeEnum.None;
        _cancelRecovery.TooltipText = "结束这次等待，以原版退出流程离开当前对局。";
        _cancelRecovery.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        _cancelRecovery.Visible = false;
        _dock.AddChild(_cancelRecovery);

        _panel = new PanelContainer { Visible = false };
        _panel.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Panel());
        _dock.AddChild(_panel);
        var frame = new VBoxContainer();
        frame.AddThemeConstantOverride("separation", 8);
        _panel.AddChild(frame);
        _dragHandle = Text("联机网络", 16, EasyTierOverlayStyle.Gold);
        _dragHandle.Name = "EasyTierNetworkDragHandle";
        _dragHandle.MouseFilter = Control.MouseFilterEnum.Stop;
        _dragHandle.MouseDefaultCursorShape = Control.CursorShape.Drag;
        _dragHandle.TooltipText = "拖动标题移动窗口 · 双击还原位置";
        _dragHandle.GuiInput += DragDock;
        frame.AddChild(_dragHandle);
        _panel.VisibilityChanged += EndDockDrag;
        _root.VisibilityChanged += PublishChatObstacle;
        _placementHud = this;
        GetWindow().FocusExited += EndDockDrag;
        _dock.MinimumSizeChanged += () => Callable.From(FitDock).CallDeferred();
        var bar = new HBoxContainer();
        bar.AddThemeConstantOverride("separation", 7);
        string[] tabs = { "拓扑图", "连接列表", "精简" };
        for (int i = 0; i < tabs.Length; i++)
        {
            int index = i;
            _tabs[i] = Action(tabs[i], () => SetView(index), toggle: true);
            bar.AddChild(_tabs[i]);
        }
        frame.AddChild(bar);
        frame.AddChild(EasyTierOverlayStyle.Divider());
        _status = Text("EasyTier", 16, Teal);
        _status.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        frame.AddChild(_status);
        _hostQuality = Text("", 16, Blue);
        _hostQuality.Visible = false;
        _hostQuality.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        frame.AddChild(_hostQuality);
        _scroll = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Auto };
        var views = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        for (int i = 0; i < _views.Length; i++)
        {
            _views[i] = new VBoxContainer { Visible = i == _tab, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            _views[i].AddThemeConstantOverride("separation", 6);
            views.AddChild(_views[i]);
        }
        _body = _views[_tab];
        _scroll.AddChild(views);
        frame.AddChild(_scroll);
        _footer = Text(Notes, 15, Muted);
        _footer.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        frame.AddChild(_footer);
        GetViewport().SizeChanged += Layout;
        Layout();
        SyncTabs();
    }

    public override void _ExitTree()
    {
        if (ReferenceEquals(_placementHud, this))
        {
            _placementHud = null;
            ChatObstacleChanged?.Invoke();
        }
        if (IsInstanceValid(GetViewport())) GetViewport().SizeChanged -= Layout;
        if (IsInstanceValid(GetWindow())) GetWindow().FocusExited -= EndDockDrag;
        if (_job is not null) _ = _job.ContinueWith(t => _ = t.Exception,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (_source is null || @event is not InputEventKey { Pressed: true, Echo: false, Keycode: Key.F9 }
            || NativeTransitionBlocksHud()) return;
        Toggle();
        GetViewport().SetInputAsHandled();
    }

    public override void _Process(double delta)
    {
        _untilState -= delta;
        var endpoint = _source;
        if (_untilState <= 0)
        {
            _untilState = 0.25;
            endpoint = EasyTierSession.GetHudEndpoint();
            var notice = endpoint is null ? EasyTierRunRecovery.TerminalNotice : EasyTierRunRecovery.Notice;
            if (_dockButtons.Visible != (endpoint is not null)) _dockButtons.Visible = endpoint is not null;
            bool invite = endpoint is not null && EasyTierSteamInvites.CanInvite;
            if (_invite.Visible != invite) _invite.Visible = invite;
            if (_recovery.Visible != (notice is not null)) _recovery.Visible = notice is not null;
            if (notice is not null && _recovery.Text != notice) _recovery.Text = notice;
            long? cancelIn = endpoint is not null ? EasyTierRunRecovery.SecondsUntilCancel : null;
            if (_cancelRecovery.Visible != cancelIn.HasValue) _cancelRecovery.Visible = cancelIn.HasValue;
            if (cancelIn is long seconds)
            {
                string title = seconds > 0 ? $"取消重连（{seconds} 秒后可用）" : "取消重连并离开对局";
                if (_cancelRecovery.Text != title) _cancelRecovery.Text = title;
                if (_cancelRecovery.Disabled != (seconds > 0)) _cancelRecovery.Disabled = seconds > 0;
            }
        }
        // F9 draws above the game's normal canvas so it can be dragged anywhere.
        // Honor native fades on this existing UI frame, not on the slower data
        // sampling clock. The separate connection / Quick SL progress overlays
        // are intentionally unaffected.
        bool show = (endpoint is not null || _recovery.Visible) && !NativeTransitionBlocksHud();
        if (_root.Visible != show)
        {
            _root.Visible = show;
            if (!show) EndDockDrag();
            else if (_open && endpoint is not null) RequestPaint();
        }
        if (!ReferenceEquals(_source, endpoint))
        {
            _source = endpoint;
            _snapshot = null;
            _snapshotAt = null;
            _graphCamera.Reset();
            _stale = false;
            _readFailureHint = null;
            _poll.Reset();
            _paintedGameQuality = null;
            PaintDock(null);
            // Never show another room's cached controls after changing the connection.
            for (int i = 0; i < _views.Length; i++) ClearView(i);
            SyncTabs();
            if (_open && endpoint is not null) RequestPaint();
        }

        if (_job is { IsCompleted: true } finished)
        {
            _job = null;
            if (finished.IsCompletedSuccessfully && ReferenceEquals(_jobSource, _source))
            {
                _snapshot = finished.Result;
                _snapshotAt = System.Environment.TickCount64;
                _stale = false;
                _readFailureHint = null;
                if (_open && _source is not null) RequestPaint();
            }
            else if (finished.IsFaulted)
            {
                _ = finished.Exception;
                if (ReferenceEquals(_jobSource, _source))
                {
                    _stale = true;
                    _readFailureHint = (finished.Exception?.GetBaseException() as EasyTierHudReadException)?.StatusHint;
                    if (_open && _source is not null) RequestPaint();
                }
            }
        }

        var gameQuality = GameQuality;
        if (!ReferenceEquals(gameQuality, _paintedGameQuality))
        {
            _paintedGameQuality = gameQuality;
            PaintDock(gameQuality);
            // A native sample doesn't have to wait for a CLI response or tab switch.
            if (show && _open && _source is not null)
            {
                _paintAfter = -1;
                Render();
            }
        }
        _poll.Advance(delta);
        if (_source is null) return;
        if (show && _open && _paintAfter >= 0 && (_paintAfter -= delta) <= 0)
        {
            _paintAfter = -1;
            Render();
        }
        if (_poll.TryTake(show && _open, pending: _job is not null))
        {
            _jobSource = _source;
            _job = EasyTierHudReader.ReadAsync(_source);
        }
    }

    private static bool NativeTransitionBlocksHud()
    {
        var game = NGame.Instance;
        if (!IsInstanceValid(game)) return false;
        var transition = game.Transition;
        if (!IsInstanceValid(transition) || !transition.IsInsideTree()) return false;
        // Fade-in can clear InTransition before the last frames finish.
        // The stock screen continues blocking input until that fade is done.
        return transition.InTransition ||
            (transition.MouseFilter == Control.MouseFilterEnum.Stop && transition.IsVisibleInTree());
    }

    private void Toggle()
    {
        if (_source is null || NativeTransitionBlocksHud()) return;
        _open = !_open;
        SyncTabs();
        if (_open) RequestPaint();
    }

    private void SetView(int index)
    {
        if (_tab == index) { SyncTabs(); return; }
        _tab = index;
        _body = _views[index];
        _scroll.ScrollVertical = 0;
        _scroll.ScrollHorizontal = 0;
        SyncTabs();
        RequestPaint();
    }

    private void SyncTabs()
    {
        if (_panel is null) return;
        _panel.Visible = _open && _source is not null;
        for (int i = 0; i < _tabs.Length; i++)
        {
            _tabs[i].SetPressedNoSignal(i == _tab);
            _views[i].Visible = i == _tab;
        }
        Layout();
    }

    private EasyTierGameQuality? GameQuality => EasyTierGameQuality.Current is { } frame
        && ReferenceEquals(frame.Endpoint, _source) ? frame : null;

    private void PaintDock(EasyTierGameQuality? frame)
    {
        string title = "网络 · F9", hint = "展开或收起网络面板";
        string? hostSummary = null;
        if (frame is { } game)
        {
            int online = game.Peers.Count;
            title = EasyTierHudText.DockQuality(game.Host, online, game.WorstRtt, game.WorstLoss) + "  ·  F9";
            if (game.Host) hostSummary = EasyTierHudText.HostSummary(online, game.WorstRtt, game.WorstLoss);
            hint = game.Host ? "房主与已连接玩家之间的最高可用游戏 RTT" : "到房主的游戏心跳往返时间和丢包估计";
        }
        if (_toggle.Text != title) _toggle.Text = title;
        if (_toggle.TooltipText != hint) _toggle.TooltipText = hint;
        bool show = hostSummary is not null;
        if (_hostQuality.Visible != show) _hostQuality.Visible = show;
        if (show && _hostQuality.Text != hostSummary) _hostQuality.Text = hostSummary!;
    }

    private void Layout()
    {
        if (_dock is null || _scroll is null) return;
        Vector2 view = GetViewport().GetVisibleRect().Size;
        float width = Math.Min(_open ? (_tab == 2 ? 430 : 1004) : 460, Math.Max(260, view.X - 32));
        float top = DefaultDockTop(view.Y);
        _dockWidth = width;
        _scroll.CustomMinimumSize = new Vector2(0, Math.Max(114, Math.Min(_tab == 2 ? 190 : 545, view.Y - top - 229)));
        _scroll.HorizontalScrollMode = _tab == 0 ? ScrollContainer.ScrollMode.Disabled : ScrollContainer.ScrollMode.Auto;
        _scroll.VerticalScrollMode = _tab == 0 ? ScrollContainer.ScrollMode.Disabled : ScrollContainer.ScrollMode.Auto;
        if (_graphViewport is not null && IsInstanceValid(_graphViewport)) _graphViewport.SetHeight(_scroll.CustomMinimumSize.Y);
        if (_detailGrid is not null && IsInstanceValid(_detailGrid)) _detailGrid.Columns = width >= 760 ? 2 : 1;
        FitDock();
    }

    private void FitDock()
    {
        if (!IsInsideTree() || !IsInstanceValid(_dock)) return;
        // Reset a former larger height after a resize or tab switch. Moving
        // the dock bypasses layout and never runs this size calculation.
        Vector2 min = _dock.GetCombinedMinimumSize();
        Vector2 intended = new(Math.Max(_dockWidth, min.X), min.Y);
        if (_dock.Size != intended) _dock.Size = intended;
        PlaceDock();
        PublishChatObstacle();
    }

    private void PublishChatObstacle()
    {
        Rect2? obstacle = _panel.IsVisibleInTree() ? _dock.GetGlobalRect() : null;
        if (_chatObstacle == obstacle) return;
        _chatObstacle = obstacle;
        ChatObstacleChanged?.Invoke();
    }

    internal static float DefaultDockTop(float height) => MathF.Round(Math.Clamp(height * 0.09f, 36f, 96f));

    private void PlaceDock()
    {
        if (!IsInsideTree() || !IsInstanceValid(_dock)) return;
        Vector2 view = GetViewport().GetVisibleRect().Size;
        Vector2 size = _dock.Size;
        Vector2 rightDock = new(view.X - size.X - 16f, DefaultDockTop(view.Y));
        // Reuse the dragged position when expanded. Keep the collapsed F9
        // button and recovery notices in the original top-right dock.
        Vector2 desired = _open ? _dockPlacement ?? rightDock : rightDock;
        Vector2 max = new(Math.Max(8, view.X - size.X - 8), Math.Max(8, view.Y - size.Y - 8));
        Vector2 position = desired.Clamp(new Vector2(8, 8), max).Round();
        if (_dock.Position != position) _dock.Position = position;
    }

    private Vector2 DockPointer(Vector2 local) =>
        _root.GetGlobalTransformWithCanvas().AffineInverse() * (_dragHandle.GetGlobalTransformWithCanvas() * local);

    private void DragDock(InputEvent input)
    {
        if (input is InputEventMouseButton { ButtonIndex: MouseButton.Left } b)
        {
            if (!b.Pressed) EndDockDrag();
            else if (b.DoubleClick)
            {
                _dockPlacement = null;
                EndDockDrag();
                PlaceDock();
                PublishChatObstacle();
            }
            else
            {
                _dockGrabOffset = DockPointer(b.Position) - _dock.Position;
                _dragHandle.MouseDefaultCursorShape = Control.CursorShape.Move;
            }
            _dragHandle.AcceptEvent();
        }
        else if (input is InputEventMouseMotion m && _dockGrabOffset is Vector2 offset)
        {
            if ((m.ButtonMask & MouseButtonMask.Left) == 0) EndDockDrag();
            else
            {
                _dockPlacement = DockPointer(m.Position) - offset;
                PlaceDock();
            }
            _dragHandle.AcceptEvent();
        }
    }

    private void EndDockDrag()
    {
        bool moved = _dockGrabOffset.HasValue;
        _dockGrabOffset = null;
        if (IsInstanceValid(_dragHandle)) _dragHandle.MouseDefaultCursorShape = Control.CursorShape.Drag;
        if (moved && IsInsideTree()) PublishChatObstacle();
    }

    private static string DescribeNodes(EasyTierHudSnapshot snapshot, EasyTierHudEndpoint? endpoint)
    {
        int relays = snapshot.Peers.Count(peer => peer.Public && !peer.Local);
        string attempted = endpoint is { ConfiguredPeerCount: > 0 }
            ? $" · 本局配置 {endpoint.ConfiguredPeerCount} 个引导地址" : "";
        string partial = snapshot.DetailIssue != EasyTierHudIssue.None ? " · 仅基本信息，连接路径或计数暂缺"
            : snapshot.OverviewIssue != EasyTierHudIssue.None ? " · 本机概况暂缺" : "";
        return $"EasyTier · 可见 {snapshot.Peers.Count} 个节点（含本机，{relays} 个中继）{attempted}{partial}";
    }

    private void RequestPaint()
    {
        // Reopen immediately with the last rendered view; first population happens after the next frames.
        if (_paintAfter < 0) _paintAfter = .05;
    }

    private void ClearView(int tab)
    {
        foreach (Node child in _views[tab].GetChildren())
        {
            _views[tab].RemoveChild(child);
            child.QueueFree();
        }
        _metricRefresh[tab].Clear();
        _layouts[tab] = null;
        if (tab == 0) { _graphViewport = null; _graph = null; }
        if (tab == 1) _detailGrid = null;
    }

    private bool LinkSampleOld => _stale || _snapshotAt is long taken &&
        System.Environment.TickCount64 - taken >= 2 * EasyTierHudPollCadence.RefreshMs;

    private void Render()
    {
        bool emptyUnavailable = _snapshot is { Peers.Count: 0 } empty
            && (empty.OverviewIssue != EasyTierHudIssue.None || empty.DetailIssue != EasyTierHudIssue.None);
        string status = _snapshot is null
            ? (_stale ? "暂时读不到本机 EasyTier 数据，正在重试" : "正在读取本机 EasyTier 数据…")
            : emptyUnavailable
                ? "暂时读不到本机 EasyTier 节点状态，正在重试"
                : (_stale ? "线路采集暂不可用 · 显示上次线路记录"
                    : LinkSampleOld ? "线路正在刷新 · 显示上次线路记录" : DescribeNodes(_snapshot, _source));
        var frame = GameQuality;
        bool useGameCompact = _tab == 2 && frame is not null && (frame.Host || _snapshot is null || emptyUnavailable);
        if (_stale && _readFailureHint is { } reason) status += $" · {reason}";
        if (useGameCompact) status += " · 下方显示游戏实测";
        if (_status.Text != status) _status.Text = status;
        string footer = _tab switch
        {
            0 => "拖动平移 · 滚轮缩放 · 适应重置。实线＝直连，虚线＝下一跳；连线数字为链路 RTT。— 表示未上报。",
            1 => Notes + " 路径仅展示可识别的节点，多于两跳时可能省略。",
            _ => useGameCompact ? "与成员列表使用同一组游戏心跳 RTT。"
                : "游戏心跳与直连链路分别标注，未测量显示 —。"
        };
        if (_footer.Text != footer) _footer.Text = footer;
        if (useGameCompact)
        {
            PaintGameCompact(frame!);
            return;
        }
        if (_snapshot is not { Peers.Count: > 0 } snapshot)
        {
            string emptyKey = _stale ? "empty-reader-error" : emptyUnavailable ? "empty-unavailable" : "empty";
            if (_layouts[_tab] == emptyKey) return;
            ClearView(_tab);
            _layouts[_tab] = emptyKey;
            _body.AddChild(Text(_stale
                ? "这是本机网络面板读取失败，不代表游戏已断开。"
                : emptyUnavailable
                    ? "暂时读不到本机 EasyTier 节点状态，正在重试；这不代表游戏已断开。"
                    : "等待 EasyTier 提供节点数据。", 15, Muted));
            return;
        }
        var endpoint = _source;
        var shown = endpoint is null ? snapshot : new EasyTierHudSnapshot(snapshot.Peers.Select(peer =>
        {
            var member = EasyTierHudRoster.Find(endpoint, peer);
            return member is null ? peer : peer with { Name = member.Name, SteamId = member.SteamId, GameId = member.GameId };
        }).ToArray());
        var displayNames = shown.Peers.ToDictionary(p => p.Id, PlayerName);
        string Nickname(EasyTierHudPeer peer) => displayNames[peer.Id];
        var byId = shown.Peers.ToDictionary(p => p.Id);
        var layoutPeers = _tab == 2 ? shown.Peers.Where(p => !p.Public) : shown.Peers;
        string layout = string.Join("\n", layoutPeers.Select(p => _tab == 2
            ? $"{p.Id}|{Nickname(p)}"
            : $"{p.Id}|{p.Local}|{p.Public}|{p.Hops}|{p.NextHop}|{p.ManagedFirstHop}|{p.ManagedDetail is not null}|{p.Ip}|{p.Name}|{Nickname(p)}|{p.Version}|{p.Nat}|{p.Tunnel}"));
        if (_layouts[_tab] == layout)
        {
            if (_tab == 0) _graph?.RefreshMetrics(byId);
            else foreach (var update in _metricRefresh[_tab]) update(byId);
            return;
        }

        int y = _scroll.ScrollVertical, x = _scroll.ScrollHorizontal, viewTab = _tab;
        ClearView(_tab);
        _layouts[_tab] = layout;
        if (_tab == 0)
        {
            _graphViewport = new EasyTierTopologyViewport(_graphCamera, _hudFont);
            _body.AddChild(_graphViewport);
            _graph = new EasyTierTopologyView(shown, _hudFont, Nickname, QualityForPeer);
            _graphViewport.SetGraph(_graph);
            Layout();
        }
        else if (_tab == 1)
        {
            _detailGrid = new GridContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            _detailGrid.AddThemeConstantOverride("h_separation", 12);
            _detailGrid.AddThemeConstantOverride("v_separation", 12);
            _body.AddChild(_detailGrid);
            Layout();
            foreach (var peer in shown.Peers) AddDetails(peer, shown, Nickname);
        }
        else
        {
            CompactRow("玩家", "延迟", header: true);
            foreach (var peer in shown.Peers.Where(p => !p.Public))
            {
                var delay = CompactRow(Nickname(peer), CompactLatency(peer));
                uint id = peer.Id;
                _metricRefresh[2].Add(peers => UpdateText(delay, CompactLatency(peers[id])));
            }
        }
        Callable.From(() =>
        {
            if (!IsInstanceValid(_scroll) || viewTab != _tab) return;
            _scroll.ScrollVertical = y;
            _scroll.ScrollHorizontal = x;
        }).CallDeferred();
    }

    private readonly List<Label> _gameCompactDelays = [];

    private void PaintGameCompact(EasyTierGameQuality frame)
    {
        var rows = new List<(ulong Id, string Name, string Delay)> { (0, LanPlayerProfileSync.ResolveLocalName(), "本机") };
        foreach (var (id, quality) in frame.Peers)
        {
            string name = LanPlayerProfileRegistry.GetKnownName(id) ?? (!frame.Host ? "房主" : $"玩家 {rows.Count}");
            rows.Add((id, name, quality.Delay()));
        }
        string signature = "native-compact\n" + string.Join("\n", rows.Select(x => $"{x.Id}|{x.Name}"));
        if (_layouts[2] != signature)
        {
            ClearView(2);
            _layouts[2] = signature;
            _gameCompactDelays.Clear();
            CompactRow("玩家", "延迟", header: true);
            foreach (var row in rows) _gameCompactDelays.Add(CompactRow(row.Name, row.Delay));
        }
        else
        {
            for (int i = 0; i < rows.Count; ++i) UpdateText(_gameCompactDelays[i], rows[i].Delay);
        }
    }

    internal static void UpdateText(Label label, string text)
    {
        if (label.Text != text) label.Text = text;
    }

    private static string PlayerName(EasyTierHudPeer peer)
    {
        if (peer.Public) return "—";
        string? name = peer.GameId != 0 ? LanPlayerProfileRegistry.GetKnownName(peer.GameId) : null;
        if (!string.IsNullOrEmpty(name)) return name;
        string fallback = peer.Local ? LanPlayerProfileSync.ResolveLocalName()
            : LanPlayerProfileSync.ResolveFriendName(peer.SteamId);
        return fallback.Length != 0 ? fallback : peer.Name;
    }

    internal readonly record struct Quality(double? Rtt, double? Loss, bool Game, bool StaleLink = false)
    {
        internal string Delay(bool local = false) => Game && !local
            ? EasyTierHudText.GameDelay(Rtt) : EasyTierHudText.Latency(local, Rtt, null);
        internal string Drop => EasyTierHudText.Loss(Loss);
        internal string Source => Game ? "游戏心跳" : !Known ? "" : StaleLink ? "上次直连链路" : "直连链路";
        internal string Detail => Delay() + "  ·  丢包 " + Drop;
        internal string Card => Delay() + " / " + Drop
            + (Game ? "  ·  游戏" : !Known ? "" : StaleLink ? "  ·  上次链路" : "  ·  链路");
        internal bool Known => Rtt is not null || Loss is not null;
        internal Color Color => !Known ? Muted : Rtt is > 160 || Loss is > 0.06 ? new("#ff908a")
            : Rtt is > 90 || Loss is > 0.02 ? Amber : Teal;
    }

    internal static Quality SampleGame(MegaCrit.Sts2.Core.Multiplayer.Game.INetGameService service, ulong id, long now)
    {
        try
        {
            var sample = service.GetStatsForPeer(id);
            // Heartbeat receive timestamps use Godot's monotonic clock, as in recovery.
            if (sample?.LastReceivedTime is ulong when && when <= (ulong)now &&
                now - (long)when < EasyTierRunRecoveryState.HeartbeatSilenceMs)
            {
                double? rtt = EasyTierHudText.ValidDelay(sample.PingMsec) ? sample.PingMsec : null;
                double? loss = EasyTierHudText.ValidLoss(sample.PacketLoss) ? sample.PacketLoss : null;
                return new Quality(rtt, loss, true);
            }
        }
        catch (InvalidOperationException) { }
        catch (KeyNotFoundException) { }
        return new(null, null, true);
    }

    private Quality QualityForPeer(EasyTierHudPeer peer)
    {
        if (!peer.Local && !peer.Public && peer.GameId != 0 && GameQuality is { } frame &&
            (frame.Host || frame.Service is NetClientGameService client && client.HostNetId == peer.GameId))
            // A missing native heartbeat isn't interchangeable with a direct EasyTier link sample.
            return frame.For(peer.GameId);
        return new Quality(peer.LinkMs, peer.LinkLoss, false, StaleLink: LinkSampleOld);
    }

    private string CompactLatency(EasyTierHudPeer peer)
    {
        var quality = QualityForPeer(peer);
        string source = quality.Source;
        return quality.Delay(peer.Local) + (peer.Local || source.Length == 0 ? "" : "  ·  " + source);
    }

    private Label CompactRow(string id, string delay, bool header = false)
    {
        var row = new HBoxContainer();
        var left = Text(id, 17, header ? Muted : Ink);
        left.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        left.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        var right = Text(delay, 17, header ? Muted : Teal);
        right.HorizontalAlignment = HorizontalAlignment.Right;
        right.CustomMinimumSize = new Vector2(85, 0);
        row.AddChild(left);
        row.AddChild(right);
        _body.AddChild(row);
        return right;
    }

    private void AddDetails(EasyTierHudPeer peer, EasyTierHudSnapshot all, Func<EasyTierHudPeer, string> nickname)
    {
        var card = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        Color roleColor = peer.Public ? Violet : peer.Local ? Blue : Teal;
        card.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(new Color("#211814"), EasyTierOverlayStyle.Hairline, 5, 12));
        var stack = new VBoxContainer();
        stack.AddThemeConstantOverride("separation", 8);
        card.AddChild(stack);
        var line = new HBoxContainer();
        line.AddThemeConstantOverride("separation", 7);
        var title = Text(peer.Public ? peer.Name : nickname(peer), 18, Ink);
        title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        title.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        line.AddChild(title);
        if (!peer.Local && peer.Hops > 0)
            line.AddChild(Pill(peer.Hops == 1 ? "直连" : $"{peer.Hops} 跳中继", peer.Hops == 1 ? Teal : Amber, borderTint: true));
        else if (!peer.Local && peer.ManagedFirstHop)
            line.AddChild(Pill("首跳中继", Amber, borderTint: true));
        line.AddChild(Pill(peer.Local ? "本机" : peer.Public ? "中继" : "玩家", roleColor));
        stack.AddChild(line);
        Quality q = QualityForPeer(peer);
        if (!peer.Local)
        {
            var quality = new HBoxContainer();
            quality.AddThemeConstantOverride("separation", 8);
            PanelContainer pill = Pill(q.Detail, q.Color, fixedWidth: false, borderTint: true);
            var pillStyle = (StyleBoxFlat)pill.GetThemeStylebox("panel");
            var value = pill.GetChild<Label>(0);
            quality.AddChild(pill);
            var kind = Text(q.Source, 13, Muted);
            kind.VerticalAlignment = VerticalAlignment.Center;
            quality.AddChild(kind);
            stack.AddChild(quality);
            uint id = peer.Id;
            Color lastColor = q.Color;
            _metricRefresh[1].Add(peers =>
            {
                var next = QualityForPeer(peers[id]);
                UpdateText(value, next.Detail);
                UpdateText(kind, next.Source);
                if (lastColor != next.Color)
                {
                    lastColor = next.Color;
                    value.AddThemeColorOverride("font_color", lastColor);
                    pillStyle.BorderColor = lastColor.Darkened(0.25f);
                }
            });
        }
        stack.AddChild(EasyTierOverlayStyle.Divider());

        if (!peer.Local)
        {
            var traffic = new HBoxContainer();
            traffic.AddThemeConstantOverride("separation", 12);
            traffic.AddChild(Metric("↑ 发送累计", peer.Sent, Blue, out var sent));
            traffic.AddChild(Metric("↓ 接收累计", peer.Received, Teal, out var received));
            stack.AddChild(traffic);
            uint id = peer.Id;
            _metricRefresh[1].Add(peers =>
            {
                UpdateText(sent, peers[id].Sent);
                UpdateText(received, peers[id].Received);
            });
        }
        var endpoint = Text($"主机 {peer.Name}   ·   虚拟 IP {peer.Ip ?? "—"}", 15, Muted);
        endpoint.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        stack.AddChild(endpoint);
        if (peer.Version is not null || peer.Nat is not null || peer.Tunnel is not null)
        {
            var meta = Text(string.Join("   ·   ", new[] { peer.Version is null ? null : "ET " + peer.Version,
                peer.Nat is null ? null : "NAT " + peer.Nat, peer.Tunnel is null ? null : "隧道 " + peer.Tunnel }
                .Where(x => x is not null)), 14, Muted);
            meta.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            stack.AddChild(meta);
        }
        if (peer.ManagedDetail is { } detail)
        {
            var live = Text(detail, 14, Muted);
            live.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            stack.AddChild(live);
            uint id = peer.Id;
            _metricRefresh[1].Add(peers => UpdateText(live, peers[id].ManagedDetail ?? ""));
        }
        stack.AddChild(Text("连接路径", 14, Ink));
        var path = new HFlowContainer();
        path.AddThemeConstantOverride("h_separation", 4);
        path.AddThemeConstantOverride("v_separation", 4);
        path.AddChild(Pill("本机", Blue));
        if (!peer.Local && peer.Hops > 0)
        {
            if (peer.Hops > 1)
            {
                var hop = all.Peers.FirstOrDefault(n => n.Id == peer.NextHop);
                path.AddChild(Text("›", 15, Muted));
                path.AddChild(Pill(hop is null ? "未知下一跳" : hop.Public ? hop.Name : nickname(hop), Violet));
                if (peer.Hops > 2) path.AddChild(Text("…", 15, Muted));
            }
            path.AddChild(Text("›", 15, Muted));
            path.AddChild(Pill(peer.Public ? peer.Name : nickname(peer), roleColor));
            if (peer.Hops > 1) path.AddChild(Text($"{peer.Hops} 跳", 14, Muted));
        }
        else if(peer.ManagedFirstHop && peer.NextHop!=0)
        {
            var relay=all.Peers.FirstOrDefault(n=>n.Id==peer.NextHop);
            path.AddChild(Text("›",15,Muted)); path.AddChild(Pill(relay?.Name??"未知中继",Violet));
            path.AddChild(Text("› … ›",15,Muted)); path.AddChild(Pill(nickname(peer),roleColor));
            path.AddChild(Text("只确认首跳",14,Muted));
        }
        else if (!peer.Local) path.AddChild(Text("路径未上报", 14, Muted));
        stack.AddChild(path);
        _detailGrid!.AddChild(card);
    }

    private Control Metric(string title, string value, Color color, out Label text)
    {
        var v = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        v.AddChild(Text(title, 13, Muted));
        text = Text(value, 15, color);
        text.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        v.AddChild(text);
        return v;
    }

    private PanelContainer Pill(string text, Color color, bool fixedWidth = true, bool borderTint = false)
    {
        var pill = new PanelContainer();
        Color border = borderTint ? color.Darkened(0.25f) : EasyTierOverlayStyle.Hairline;
        pill.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(new Color("#34271e"), border, 3, 4));
        var label = Text(text, 14, color);
        if (fixedWidth)
        {
            label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            label.CustomMinimumSize = new Vector2(Math.Min(164, _hudFont.GetStringSize(text, fontSize: 14).X), 0);
        }
        else
        {
            // Word-wrap long quality readings when the available width is small.
            label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            label.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            pill.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        }
        pill.AddChild(label);
        return pill;
    }

    private Label Text(string value, int size, Color color) => MakeLabel(_hudFont, value, size, color);

    internal static Label MakeLabel(Font font, string value, int size, Color color)
    {
        var result = new Label { Text = value, MouseFilter = Control.MouseFilterEnum.Ignore };
        result.AddThemeFontOverride("font", font);
        result.AddThemeFontSizeOverride("font_size", size);
        result.AddThemeColorOverride("font_color", color);
        return result;
    }

    private Button Action(string name, Action handler, bool toggle = false)
    {
        var b = new Button { Text = name, ToggleMode = toggle, FocusMode = Control.FocusModeEnum.None };
        b.AddThemeFontOverride("font", _hudFont);
        b.AddThemeFontSizeOverride("font_size", 17);
        b.AddThemeColorOverride("font_color", Ink);
        b.Pressed += () => handler();
        return b;
    }


}

internal sealed partial class EasyTierTopologyView : Control
{
    private const float CardWidth = 240, CardHeight = 158, Gap = 73, SubColGap = 24, RowGap = 22, Left = 17;
    private const int MaxPerColumn = 5;
    private const int Header = 50;
    private static readonly Color Blue = EasyTierOverlayStyle.Blue, Violet = EasyTierOverlayStyle.Violet, Mint = EasyTierOverlayStyle.Leaf;
    private static readonly Color SolidTrail = new("#c5a16a"), RelayTrail = new("#ab8aaf");
    private static StyleBoxFlat? _localCard, _playerCard, _relayCard;
    private readonly EasyTierHudSnapshot? _snapshot;
    private readonly Dictionary<uint, Rect2> _nodes = new();
    private readonly List<(Vector2[] Points, bool Dashed)> _wires = new();
    private readonly Font? _font;
    private readonly Func<EasyTierHudPeer, string>? _nickname;
    private readonly Func<EasyTierHudPeer, EasyTierNetworkHud.Quality>? _quality;
    private EasyTierHudPeer? _local;

    public EasyTierTopologyView() { }
    internal EasyTierTopologyView(EasyTierHudSnapshot snapshot, Font font,
        Func<EasyTierHudPeer, string> nickname, Func<EasyTierHudPeer, EasyTierNetworkHud.Quality> quality)
    {
        _snapshot = snapshot;
        _font = font;
        _nickname = nickname;
        _quality = quality;
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = true;
    }

    private readonly List<Action<IReadOnlyDictionary<uint, EasyTierHudPeer>>> _refresh = [];

    internal void RefreshMetrics(IReadOnlyDictionary<uint, EasyTierHudPeer> peers)
    {
        foreach (var update in _refresh) update(peers);
    }

    public override void _Ready()
    {
        if (_snapshot is null) return;
        _local = _snapshot.Peers.FirstOrDefault(p => p.Local);
        var first = _snapshot.Peers.Where(p => !p.Local && p.Hops == 1).ToArray();
        var farther = _snapshot.Peers.Where(p => !p.Local && p.Hops != 1).ToArray();
        int firstCols = first.Length == 0 ? 0 : (first.Length + MaxPerColumn - 1) / MaxPerColumn;
        int firstRows = firstCols == 0 ? 0 : (first.Length + firstCols - 1) / firstCols;
        int fartherCols = farther.Length == 0 ? 0 : (farther.Length + MaxPerColumn - 1) / MaxPerColumn;
        int fartherRows = fartherCols == 0 ? 0 : (farther.Length + fartherCols - 1) / fartherCols;
        int rows = Math.Max(1, Math.Max(firstRows, fartherRows));
        float height = Header + rows * CardHeight + (rows - 1) * RowGap;
        float y = Header + MathF.Round((height - Header - CardHeight) / 2);
        if (_local is not null) PlaceAt(_local, Left, y);

        float firstStartX = Left + CardWidth + Gap;
        for (int i = 0; i < first.Length; i++)
        {
            int subCol = i / firstRows;
            int row = i % firstRows;
            PlaceAt(first[i], firstStartX + subCol * (CardWidth + SubColGap), Header + row * (CardHeight + RowGap));
        }

        // Sort multi-hop peers by their parent next-hop Y to minimize edge crossings.
        if (farther.Length > 1)
        {
            Array.Sort(farther, (a, b) =>
            {
                float ay = _nodes.TryGetValue(a.NextHop, out Rect2 ar) ? ar.GetCenter().Y : float.MaxValue;
                float by = _nodes.TryGetValue(b.NextHop, out Rect2 br) ? br.GetCenter().Y : float.MaxValue;
                int cmp = ay.CompareTo(by);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });
        }
        float fartherStartX = firstCols > 0
            ? firstStartX + firstCols * CardWidth + (firstCols - 1) * SubColGap + Gap
            : firstStartX;
        for (int i = 0; i < farther.Length; i++)
        {
            int subCol = i / fartherRows;
            int row = i % fartherRows;
            PlaceAt(farther[i], fartherStartX + subCol * (CardWidth + SubColGap), Header + row * (CardHeight + RowGap));
        }

        float contentRight = _nodes.Count > 0 ? _nodes.Values.Max(r => r.End.X) : Left + CardWidth;
        float width = Math.Max(Left * 2 + CardWidth * 2 + Gap, contentRight + Left);
        CustomMinimumSize = new Vector2(width, Math.Max(250, height + 18));
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        PlaceLabel(new Rect2(Left, 12, 132, 25), $"● 本机 {(_local is null ? 0 : 1)}", 15, Blue);
        PlaceLabel(new Rect2(Left + 142, 12, 155, 25), $"● 中继 {_snapshot.Peers.Count(p => p.Public)}", 15, Violet);
        PlaceLabel(new Rect2(Left + 302, 12, 153, 25), $"● 玩家 {_snapshot.Peers.Count(p => !p.Public && !p.Local)}", 15, Mint);
        foreach (var peer in _snapshot.Peers.Where(p => !p.Local))
        {
            if (peer.Hops != 1 && peer.NextHop == 0) continue; // Unknown, not the synthetic local node.
            uint parent = peer.Hops == 1 ? _local?.Id ?? 0 : peer.NextHop;
            if (parent == peer.Id || !_nodes.TryGetValue(parent, out Rect2 from) ||
                !_nodes.TryGetValue(peer.Id, out Rect2 to) || from.Position.X >= to.Position.X) continue;
            var a = new Vector2(from.End.X, from.GetCenter().Y);
            var b = new Vector2(to.Position.X, to.GetCenter().Y);
            Vector2[] curve = Enumerable.Range(0, 25).Select(i => Curve(a, b, i / 24f)).ToArray();
            _wires.Add((curve, peer.Hops != 1));
            if (peer.Hops == 1 && first.Length <= 4)
            {
                var middle = curve[12];
                var edge = PlaceLabel(new Rect2(middle.X - 34, middle.Y - 26, 68, 21),
                    peer.LinkMs is > 0 ? EasyTierHudText.Latency(false, null, peer.LinkMs) : "", 13, Blue, centered: true);
                uint id = peer.Id;
                _refresh.Add(peers => EasyTierNetworkHud.UpdateText(edge, peers[id].LinkMs is > 0
                    ? EasyTierHudText.Latency(false, null, peers[id].LinkMs) : ""));
            }
        }
        foreach (var peer in _snapshot.Peers)
        {
            if (!_nodes.TryGetValue(peer.Id, out Rect2 box)) continue;
            var q = _quality!(peer);
            string role = peer.Local ? "本机" : peer.Public ? "中继" : "玩家";
            Color roleColor = peer.Local ? Blue : peer.Public ? Violet : Mint;
            float x = box.Position.X + 12, y0 = box.Position.Y;
            PlaceLabel(new Rect2(x, y0 + 5, CardWidth - 65, 31),
                peer.Public ? peer.Name : _nickname!(peer), 17, roleColor);
            PlaceLabel(new Rect2(box.End.X - 50, y0 + 7, 42, 27), role, 13, roleColor, centered: true);
            PlaceLabel(new Rect2(x, y0 + 43, CardWidth - 24, 20),
                "IP  " + (peer.Ip ?? "—"), 15, EasyTierOverlayStyle.Ink);
            if (peer.Local)
                PlaceLabel(new Rect2(x, y0 + 67, CardWidth - 24, 20), peer.Name, 15, Blue);
            else
            {
                var qualityLabel = PlaceLabel(new Rect2(x, y0 + 66, CardWidth - 24, 22),
                    q.Card, 16, q.Color);
                if (!peer.Public && peer.Name != _nickname!(peer))
                    PlaceLabel(new Rect2(x, y0 + 89, CardWidth - 24, 20), "主机  " + peer.Name, 14, EasyTierOverlayStyle.Muted);
                var sent = PlaceLabel(new Rect2(x, y0 + 111, CardWidth - 24, 20), "↑ " + peer.Sent, 14, EasyTierOverlayStyle.Ink);
                var received = PlaceLabel(new Rect2(x, y0 + 132, CardWidth - 24, 20), "↓ " + peer.Received, 14, EasyTierOverlayStyle.Ink);
                uint id = peer.Id;
                Color last = q.Color;
                _refresh.Add(peers =>
                {
                    var current = peers[id];
                    var next = _quality!(current);
                    EasyTierNetworkHud.UpdateText(qualityLabel, next.Card);
                    EasyTierNetworkHud.UpdateText(sent, "↑ " + current.Sent);
                    EasyTierNetworkHud.UpdateText(received, "↓ " + current.Received);
                    if (last != next.Color)
                    {
                        last = next.Color;
                        qualityLabel.AddThemeColorOverride("font_color", last);
                    }
                });
            }
        }
        QueueRedraw();
    }

    private void PlaceAt(EasyTierHudPeer peer, float x, float y) =>
        _nodes[peer.Id] = new Rect2(x, y, CardWidth, CardHeight);

    private Label PlaceLabel(Rect2 box, string text, int size, Color color, bool centered = false)
    {
        var label = EasyTierNetworkHud.MakeLabel(_font!, text, size, color);
        label.HorizontalAlignment = centered ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        label.VerticalAlignment = VerticalAlignment.Center;
        label.ClipText = true;
        label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        AddChild(label);
        label.Position = box.Position;
        label.Size = box.Size;
        return label;
    }

    private static Vector2 Curve(Vector2 a, Vector2 b, float t)
    {
        float s = 1 - t;
        float bend = (b.X - a.X) * 0.53f;
        return s * s * s * a + 3 * s * s * t * (a + new Vector2(bend, 0)) +
            3 * s * t * t * (b - new Vector2(bend, 0)) + t * t * t * b;
    }

    public override void _Draw()
    {
        if (_snapshot is null) return;
        foreach (var wire in _wires)
        {
            var points = wire.Points;
            Color tint = wire.Dashed ? RelayTrail : SolidTrail;
            if (wire.Dashed)
                for (int i = 0; i < points.Length - 1; i += 3)
                    DrawLine(points[i], points[Math.Min(i + 2, points.Length - 1)], tint, 2, true);
            else DrawPolyline(points, tint, 2.5f, true);
            DrawCircle(points[0], 4f, tint, antialiased: true);
            DrawCircle(points[^1], 4f, tint, antialiased: true);
        }
        foreach (var peer in _snapshot.Peers)
        {
            if (!_nodes.TryGetValue(peer.Id, out Rect2 box)) continue;
            var card = peer.Public
                ? (_relayCard ??= EasyTierOverlayStyle.Box(new Color("#2a2026"), RelayTrail, 5, 0))
                : peer.Local
                    ? (_localCard ??= EasyTierOverlayStyle.Box(new Color("#34271a"), SolidTrail, 5, 0))
                    : (_playerCard ??= EasyTierOverlayStyle.Box(new Color("#26231b"), new Color("#8e9874"), 5, 0));
            DrawStyleBox(card, box);
            DrawLine(box.Position + new Vector2(9, 37),
                box.Position + new Vector2(box.Size.X - 9, 37), EasyTierOverlayStyle.Hairline);
        }
    }
}
