using MegaCrit.Sts2.Core.Multiplayer;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Platform.Steam;
using Steamworks;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;

using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal sealed record EasyTierRoom(string Name, string Secret)
{
    internal const string HostIp = "10.0.0.1";
    private const string Prefix = "sts2et1";
    internal string? RelayKey { get; set; }
    internal string? BackupKey { get; set; }
    internal bool BondSingle { get; set; }
    internal string? ExtraKeys { get; set; }
    internal string[] RelayKeys=>new[]{RelayKey,BackupKey}.OfType<string>()
        .Concat(ExtraKeys?.Split('.')??[]).ToArray();
    internal string EncodedRelayKey => RelayKey ?? "";

    internal static EasyTierRoom Create() => new(
        "sts2-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(),
        Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant());

    public override string ToString() => "EasyTier room (credentials hidden)";

    // For matching host/guest diagnostics only. Not a credential or a join token.
    internal string CheckTag() => Convert.ToHexString(
        HMACSHA256.HashData(Convert.FromHexString(Secret),
            Encoding.ASCII.GetBytes("sts2-easytier-room-check-v1:" + Name)).AsSpan(0, 5));

    internal string Encode() => RelayKey is null ? $"{Prefix}.{Name}.{Secret}"
        : BackupKey is null ? $"sts2et{(BondSingle?5:2)}.{Name}.{Secret}.{RelayKey}"
        : ExtraKeys is null ? $"sts2et3.{Name}.{Secret}.{RelayKey}.{BackupKey}"
        : $"sts2et4.{Name}.{Secret}.{RelayKey}.{BackupKey}.{ExtraKeys}";

    internal const int MaxPastedCodeLength = 2048;
    private const string CodePattern = @"(?:sts2et1\.sts2-([a-f0-9]{24})\.([a-f0-9]{48})|sts2et2\.sts2-([a-f0-9]{24})\.([a-f0-9]{48})\.([a-f0-9]{16})|sts2et3\.sts2-([a-f0-9]{24})\.([a-f0-9]{48})\.([a-f0-9]{16})\.([a-f0-9]{16})|sts2et4\.sts2-([a-f0-9]{24})\.([a-f0-9]{48})\.([a-f0-9]{16}(?:\.[a-f0-9]{16}){2,3})|sts2et5\.sts2-([a-f0-9]{24})\.([a-f0-9]{48})\.([a-f0-9]{16}))";
    private static readonly Regex WholeCode = new(@"\A" + CodePattern + @"\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex EmbeddedCode = new(@"(?<![a-z0-9._-])" + CodePattern + @"(?![a-z0-9_-]|\.[a-z0-9._-])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex CheckNumber = new(@"\A[0-9a-f]{10}\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static EasyTierRoom Decode(string text)
    {
        if (text.Length > MaxPastedCodeLength)
            throw new InvalidOperationException("粘贴的文字太长。请只复制房主的完整房间码。");

        // Undo common chat/paste formatting without guessing or accepting
        // missing credential characters. This does not change the wire format.
        var clean = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c is '\u200B' or '\u2060' or '\uFEFF') continue;
            clean.Append(c switch
            {
                '．' => '.', '－' => '-',
                >= '０' and <= '９' or >= 'Ａ' and <= 'Ｚ' or >= 'ａ' and <= 'ｚ' => (char)(c - 0xFEE0),
                _ => c
            });
        }

        string code = clean.ToString().Trim();
        if (code.Length == 0)
            throw new InvalidOperationException("没读到房间码。请让房主点「复制完整房间码」，再重新复制并粘贴。");
        if (CheckNumber.IsMatch(code))
            throw new InvalidOperationException("这 10 位是房间核对号，不能加入。请让房主点「复制完整房间码」，发送完整房间码。");

        string alone = code.Trim(' ', '\r', '\n', '\t', '`', '"', '\'', '“', '”', '‘', '’', '「', '」');
        string compact = string.Concat(alone.Where(c => !char.IsWhiteSpace(c)));
        Match match = WholeCode.Match(compact);
        if (!match.Success)
        {
            MatchCollection embedded = EmbeddedCode.Matches(code);
            if (embedded.Count > 1)
                throw new InvalidOperationException("这段文字里有多个房间码。请只粘贴房主当前发的那个。");
            if (embedded.Count == 1) match = embedded[0];
        }

        if (!match.Success)
            throw new InvalidOperationException("没识别到完整房间码。请重新复制房主发的、完整房间码；不要只复制房间核对号。");
        if(match.Groups[15].Success)
            return new EasyTierRoom("sts2-"+match.Groups[13].Value.ToLowerInvariant(),match.Groups[14].Value.ToLowerInvariant())
                {RelayKey=match.Groups[15].Value.ToLowerInvariant(),BondSingle=true};
        if(match.Groups[12].Success)
        {
            string[] keys=match.Groups[12].Value.ToLowerInvariant().Split('.');
            if(keys.Distinct().Count()!=keys.Length)throw new InvalidOperationException("房间码的节点重复。");
            return new EasyTierRoom("sts2-"+match.Groups[10].Value.ToLowerInvariant(),match.Groups[11].Value.ToLowerInvariant())
                {RelayKey=keys[0],BackupKey=keys[1],ExtraKeys=string.Join(".",keys.Skip(2))};
        }
        if (match.Groups[9].Success)
        {
            string primary=match.Groups[8].Value.ToLowerInvariant(), backup=match.Groups[9].Value.ToLowerInvariant();
            if(primary==backup) throw new InvalidOperationException("房间码的主备节点重复。");
            return new EasyTierRoom("sts2-"+match.Groups[6].Value.ToLowerInvariant(),match.Groups[7].Value.ToLowerInvariant())
                {RelayKey=primary,BackupKey=backup};
        }
        return match.Groups[5].Success ? new EasyTierRoom("sts2-" + match.Groups[3].Value.ToLowerInvariant(),
            match.Groups[4].Value.ToLowerInvariant()) { RelayKey = match.Groups[5].Value.ToLowerInvariant() }
            : new EasyTierRoom("sts2-" + match.Groups[1].Value.ToLowerInvariant(),match.Groups[2].Value.ToLowerInvariant());
    }
}

internal static class EasyTierSession
{
    private static readonly object Gate = new();
    private static readonly Dictionary<ulong,(uint Target, ManagedProof.ManagedDirectRendezvous Pair)> DirectPairs = new();

    private static void ClearDirectPairs()
    {
        foreach(var entry in DirectPairs.Values) entry.Pair.Dispose();
        DirectPairs.Clear();
    }

    internal static void TickDirectConnections()
    {
        lock(Gate)
        {
            if(_process is not {DirectEnabled:true, Bond: {} bond} ||
                _hudEndpoint is not {} hud || _hudService is not {IsConnected:true} service) return;
#if STS2_DIRECT_LAB
            if (ManagedProof.ManagedStun.FixtureServer is null) return; // no public egress in lab builds
#endif
            var peers = service is NetHostGameService host
                ? host.ConnectedPeers.Where(p=>p.readyForBroadcasting).Select(p=>p.peerId).Take(15).ToArray()
                : service is NetClientGameService {HostNetId:not 0} guest ? new[]{guest.HostNetId} : [];
            foreach(ulong id in DirectPairs.Keys.Where(id=>!peers.Contains(id)).ToArray())
            {
                DirectPairs[id].Pair.Dispose();DirectPairs.Remove(id);
            }
            foreach(ulong id in peers)
            {
                if(!DirectPairs.TryGetValue(id,out var entry))
                {
                    uint target=bond.ResolveDirectTarget(EasyTierHudRoster.DirectToken(hud,id));
                    if(target==0 || DirectPairs.Values.Any(pair=>pair.Target==target)) continue;
                    var pair=new ManagedProof.ManagedDirectRendezvous(service,bond,id,target);
                    DirectPairs[id]=entry=(target,pair);
                }
                entry.Pair.Tick();
            }
        }
    }

    private static TransportSession? _process;
    private static EasyTierHudEndpoint? _hudEndpoint;
    private static INetGameService? _hudService;
    private static Action<NetErrorInfo>? _onDisconnected;
    private static Lease? _lease;
    private static bool _connectionEstablished;
    private static bool _stopping;
    private const long QuickHoldMs = 20_000;
    private const long GuestLobbyQuitDrainMs = 750;
    private static long _guestLobbyQuitDrainUntil;
    private sealed class QuickHold(Lease lease, INetGameService service)
    {
        internal readonly Lease Lease = lease;
        internal readonly INetGameService Service = service;
        internal readonly long ArmedUntil = Environment.TickCount64 + QuickHoldMs;
        internal long DetachedUntil;
        internal bool Detached => DetachedUntil != 0;
        internal bool Expired(long now) => now >= (Detached ? DetachedUntil : ArmedUntil);
    }
    private static QuickHold? _quickHold;
    internal sealed class Lease(ushort port, EasyTierRoom room, bool host)
    {
        internal ushort ForwardPort { get; } = port;
        internal ushort Port => EnetPath?.Port ?? ForwardPort;
        internal EasyTierEnetMtu? EnetPath { get; set; }
        internal EasyTierRoom Room { get; } = room;
        internal bool Host { get; } = host;
        internal EasyTierDiagnostics.Attempt? Diagnostic { get; set; }
        internal EasyTierConnectProgress.Operation? Progress { get; set; }
    }
    private static readonly string ModDirectory =
        Path.GetDirectoryName(typeof(EasyTierSession).Assembly.Location) ?? AppContext.BaseDirectory;

    static EasyTierSession()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
    }

    internal static bool IsRunning
    {
        get
        {
            lock (Gate) return _lease is not null;
        }
    }

    internal static EasyTierHudEndpoint? GetHudEndpoint()
    {
        lock (Gate) return _process is not null && !_process.HasExited ? _hudEndpoint : null;
    }

    // A client service remains IsConnected=false past transport ACK, until native version checks finish.
    internal static void AttachGameService(Lease lease, INetGameService service)
    {
        lock (Gate)
        {
            EnsureCurrent(lease);
            if (_hudService is not null)
                throw new InvalidOperationException("此远程房间已绑定游戏连接。");
            _hudService = service;
            _connectionEstablished = service.IsConnected;
            EasyTierDiagnostics.Note(lease.Diagnostic, $"game.service.attached connected={service.IsConnected}");
            _onDisconnected = reason =>
            {
                lock (Gate)
                {
                    if (!ReferenceEquals(lease, _lease) || !ReferenceEquals(service, _hudService)) return;
                    string reasonName = reason.GetReason().ToString();
                    EasyTierRunRecovery.ReportServiceDisconnected(service, reason);
                    EasyTierDiagnostics.Disconnected(lease.Diagnostic, reasonName, reason.SelfInitiated);
                    if (!lease.Host) lease.Progress?.NoteNativeFailure(reasonName);
                    if (!_stopping && _quickHold is { Detached: false } hold && ReferenceEquals(hold.Lease, lease)
                        && ReferenceEquals(hold.Service, service) && !hold.Expired(Environment.TickCount64)
                        && reason.GetReason() == NetError.Quit && reason.SelfInitiated == lease.Host)
                    {
                        hold.DetachedUntil = Environment.TickCount64 + QuickHoldMs;
                        DetachGameService();
                        // The adapter remembers the old native client's UDP source. Replace it
                        // on attach; keep the EasyTier child, forward port and virtual route.
                        lease.EnetPath?.Dispose();
                        lease.EnetPath = null;
                        if (_process is not null) _process.SourcePort = 0;
                        EasyTierDiagnostics.Note(lease.Diagnostic, "easy.quick_reload.held");
                    }
                    else if (ShouldDrainGuestLobbyQuit(lease.Host, _stopping, reason.GetReason(),
                        reason.SelfInitiated, RunManager.Instance is { IsInProgress: true }))
                    {
                        // Native lobby cleanup flushes Quit into the loopback adapter, then
                        // raises this event synchronously before destroying ENet. Destroying
                        // the adapter/child now can drop that datagram and leave the host's
                        // native peer occupied until timeout. Keep only the old forwarding path.
                        _guestLobbyQuitDrainUntil = Environment.TickCount64 + GuestLobbyQuitDrainMs;
                        DetachGameService();
                        EasyTierDiagnostics.Note(lease.Diagnostic, "easy.guest_lobby_quit.draining");
                    }
                    else StopCore();
                }
            };
            service.Disconnected += _onDisconnected;
        }
    }

    internal static bool ShouldDrainGuestLobbyQuit(bool host, bool stopping, NetError reason,
        bool selfInitiated, bool runInProgress) =>
        !host && !stopping && reason == NetError.Quit && selfInitiated && !runInProgress;

    internal static bool TryArmQuickReload(INetGameService service, EasyTierRoom room)
    {
        lock (Gate)
        {
            if (_lease is not { } lease || !ReferenceEquals(lease.Room, room)
                || !ReferenceEquals(service, _hudService) || !service.IsConnected
                || _process is not { HasExited: false } || _stopping) return false;
            _quickHold = new QuickHold(lease, service);
            return true;
        }
    }

    internal static void CancelQuickReload(INetGameService service, EasyTierRoom room)
    {
        lock (Gate)
        {
            if (_quickHold is not { } hold || !ReferenceEquals(hold.Service, service)
                || !ReferenceEquals(hold.Lease.Room, room)) return;
            _quickHold = null;
            if (hold.Detached && ReferenceEquals(hold.Lease, _lease)) StopCore();
        }
    }

    internal static bool CanStartQuickReload(EasyTierRoom room, bool host)
    {
        lock (Gate)
            return _process is null or { HasExited: true } || MatchesDetached(room, host);
    }

    private static bool MatchesDetached(EasyTierRoom room, bool host) =>
        !_stopping && _hudService is null && _process is { HasExited: false } &&
        _quickHold is { Detached: true } hold && !hold.Expired(Environment.TickCount64) &&
        ReferenceEquals(hold.Lease, _lease) && ReferenceEquals(room, hold.Lease.Room) && host == hold.Lease.Host;

    private static Lease? AdoptQuickReload(EasyTierRoom room, bool host)
    {
        lock (Gate)
        {
            if (_quickHold is { Detached: true } hold && hold.Expired(Environment.TickCount64)) StopCore();
            if (!MatchesDetached(room, host)) return null;
            Lease previous = _lease!;
            var fresh = new Lease(previous.ForwardPort, room, host) { Diagnostic = previous.Diagnostic };
            try
            {
                if (!host) { fresh.EnetPath = new EasyTierEnetMtu(fresh.ForwardPort); _process!.SourcePort = fresh.EnetPath.Port; }
            }
            catch (SocketException)
            {
                StopCore();
                return null;
            }
            _quickHold = null;
            _lease = fresh;
            // A fresh lease fences any asynchronous Stop(oldLease) from killing the surviving core.
            EasyTierDiagnostics.Note(fresh.Diagnostic, "easy.quick_reload.reused");
            if (!host) LanQuickReloadProgress.NoteGuestRoute(room, localReady: true, enteringHandshake: true);
            return fresh;
        }
    }

    private static void DetachGameService()
    {
        ClearDirectPairs();
        if (_hudService is not null && _onDisconnected is not null)
            _hudService.Disconnected -= _onDisconnected;
        _hudService = null;
        _onDisconnected = null;
        _connectionEstablished = false;
    }

    internal static void EnsureCurrent(Lease lease)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(_lease, lease) || _stopping)
                throw new OperationCanceledException("远程联机已取消。");
            if (_process is null || _process.HasExited)
                throw new InvalidOperationException("EasyTier 联机服务已停止。");
            if (lease.EnetPath is { IsRunning: false })
                throw new InvalidOperationException("EasyTier 本地 ENet 转发已退出。");
        }
    }

    internal static void ObserveNativeGuest(object service, bool versionValidated)
    {
        lock (Gate)
        {
            if (_lease is not { Host: false } guest || !ReferenceEquals(_hudService, service)) return;
            guest.Progress?.AdvanceGuest(versionValidated ? EasyTierConnectProgress.Stage.GuestRoster
                : EasyTierConnectProgress.Stage.GuestVersion);
            if (versionValidated) LanQuickReloadProgress.NoteGuestRoster(guest.Room);
        }
    }

    internal static void TickLifecycle()
    {
        INetGameService? serviceToDisconnect = null;
        lock (Gate)
        {
            if (_process is null) return;
            if (_quickHold is { } hold && hold.Expired(Environment.TickCount64))
            {
                _quickHold = null;
                if (hold.Detached) { StopCore(); return; }
            }
            if ((_hudEndpoint is not null && _process.HasExited) || _lease?.EnetPath is { IsRunning: false })
            {
                serviceToDisconnect = _hudService;
                StopCore();
            }
            else if (_stopping || (_guestLobbyQuitDrainUntil != 0 &&
                Environment.TickCount64 >= _guestLobbyQuitDrainUntil))
            {
                StopCore();
            }
            else if (_hudService is { } service)
            {
                bool connected = service.IsConnected;
                if (_connectionEstablished && !connected)
                    StopCore();
                else if (!_connectionEstablished && connected)
                {
                    _connectionEstablished = true;
                    EasyTierDiagnostics.Note(_lease?.Diagnostic, "game.service.version_validated");
                    if (_lease is { Host: false } joined)
                    {
                        joined.Progress?.AdvanceGuest(EasyTierConnectProgress.Stage.GuestRoster);
                        LanQuickReloadProgress.NoteGuestRoster(joined.Room);
                    }
                }
            }
        }
        DisconnectGame(serviceToDisconnect);
    }

    internal static INetGameService? GetHudGameService()
    {
        lock (Gate)
            return _hudEndpoint is not null && _process is not null && !_process.HasExited
                ? _hudService : null;
    }

    internal static EasyTierHudEndpoint? GetHudEndpointForService(INetGameService? service)
    {
        lock (Gate)
            return service is not null && ReferenceEquals(service, _hudService) &&
                _process is not null && !_process.HasExited ? _hudEndpoint : null;
    }

    internal static EasyTierHudEndpoint? GetRecoveryEndpointForService(INetGameService service)
    {
        lock (Gate)
            return ReferenceEquals(service, _hudService) && _process is { HasExited: false } && !_stopping
                && !(_quickHold is { } hold && ReferenceEquals(service, hold.Service)
                    && !hold.Expired(Environment.TickCount64)) ? _hudEndpoint : null;
    }

    internal static EasyTierRoom? GetRoomForService(INetGameService service, bool host)
    {
        lock (Gate)
            return _lease is { } lease && lease.Host == host && ReferenceEquals(service, _hudService)
                && _process is { HasExited: false } && !_stopping ? lease.Room : null;
    }

    internal static string RelayKey(Uri uri)
    {
        var key = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0,8)).ToLowerInvariant();
    }

    internal static async Task<ManagedProof.RelayDiscovery.Endpoint[]> SelectRelays(
        IEnumerable<string> enabled, bool host, string? relayKey, CancellationToken ct)
    {
        if (!host && relayKey is null)
            throw new InvalidOperationException("此房间码未包含中继标识。请向房主索取新版房间码。");
        var relays=await ManagedProof.RelayDiscovery.Resolve(enabled,ct);
        ct.ThrowIfCancellationRequested();
        if (!host)
        {
            var matching=relays.FirstOrDefault(r=>RelayKey(r.Uri)==relayKey);
            if (matching is null) throw new InvalidOperationException("本机启用的节点中未找到房主选用的中继。请检查节点订阅或向房主索取当前房间码。");
            return [matching];
        }
        if (relays.Length==0) throw new EasyTierNodesNotConfiguredException();
        return relays.OrderByDescending(r=>RelayKey(r.Uri)==relayKey).Take(16).ToArray();
    }

    private static bool IsStoppingCurrent(Lease lease)
    {
        lock (Gate) return !ReferenceEquals(_lease, lease) || _stopping;
    }

    private static bool IsStartupTransportError(Exception ex) =>
        ex is SocketException or IOException or OperationCanceledException or TimeoutException
            or InvalidDataException or System.Net.WebSockets.WebSocketException;

    internal static InvalidOperationException ClassifyStartupFailure(Exception? error, bool host, EasyTierRoom room, bool relayConnected)
    {
        string tag = room.CheckTag();
        if (host)
        {
            return error is OperationCanceledException or TimeoutException
                ? new InvalidOperationException($"连接已启用的中继节点超时（核对号 {tag}）。请检查网络或在「EasyTier 节点设置」中切换可用节点后重试。", error)
                : new InvalidOperationException($"没有连上任何已启用的 TCP/UDP/WSS 中继（核对号 {tag}）。请检查网络或在「EasyTier 节点设置」中启用可用节点后重试。", error);
        }
        if (error is OperationCanceledException or TimeoutException)
        {
            return relayConnected
                ? new InvalidOperationException($"未找到房主的 EasyTier 路由（核对号 {tag}）。请确认房主仍在房间，并与房主核对当前大厅显示的号码。如果号码相同仍找不到路由，房主可以退出大厅后选「换新房间码续局」，再私下发送新码。", error)
                : new InvalidOperationException($"连接中继节点超时（核对号 {tag}）。请检查网络连接与「EasyTier 节点设置」，确认节点可用后重试。", error);
        }
        return new InvalidOperationException($"连接中继节点失败（核对号 {tag}）。请检查网络连接、防火墙或「EasyTier 节点设置」后重试。", error);
    }

    internal static async Task<Lease> StartAsync(EasyTierRoom room, bool host, bool quickReload = false,
        EasyTierConnectProgress.Operation? progress = null)
    {
        CancellationToken token = progress?.Token ?? CancellationToken.None;
        token.ThrowIfCancellationRequested();
        if (quickReload && AdoptQuickReload(room, host) is { } held) return held;
        EasyTierPeerSelection selection;
        try { selection = EasyTierPeerCatalog.LoadCurrent(ModDirectory); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new InvalidOperationException("无法读取 EasyTier 节点设置。请在「EasyTier 节点设置」中检查并重新保存。", ex);
        }
        // Fail before allocating ports or launching transport when the player explicitly disabled all remote nodes.
        if (selection.Enabled.Length == 0) throw new EasyTierNodesNotConfiguredException();
        ushort port;
        try { port = host ? LanConnectConstants.DefaultPort : ReserveUdpPort(); }
        catch (SocketException ex)
        {
            throw new InvalidOperationException("无法分配本地 UDP 转发端口。请检查本机防火墙或端口占用后重试。", ex);
        }
        var lease = new Lease(port, room, host) { Progress = progress };
        lock (Gate)
        {
            if (_process is { HasExited: true }) StopCore();
            if (_lease is not null) throw new InvalidOperationException("已有远程联机网络。");
            _lease = lease;
            lease.Diagnostic = EasyTierDiagnostics.Begin(host);
            EasyTierDiagnostics.Note(lease.Diagnostic, $"easy.room.check tag={room.CheckTag()}");
            EasyTierDiagnostics.Note(lease.Diagnostic, $"easy.route_policy mode={(selection.LatencyFirst ? "latency_first" : "shortest_hop")}");
        }
        try
        {
            if (!host && room.RelayKey is null)
                throw new InvalidOperationException("请向房主索取新版房间码。");
            if (!host)
                progress?.AdvanceGuest(EasyTierConnectProgress.Stage.GuestRelays);
            var resolved = await ManagedProof.RelayDiscovery.Resolve(selection.Enabled, token);
            token.ThrowIfCancellationRequested();
            if (IsStoppingCurrent(lease))
                throw new OperationCanceledException("远程联机已取消。");
            ManagedProof.RelayDiscovery.Endpoint[][] options;
            bool reuse = room.RelayKey is not null;
            if (host && !reuse)
            {
                var ordered = resolved.DistinctBy(e => RelayKey(e.Uri)).Take(16).ToArray();
                if (ordered.Length == 0) throw new EasyTierNodesNotConfiguredException();
                var available = ordered.ToList();
                var groups = new List<ManagedProof.RelayDiscovery.Endpoint[]>();
                string RelayHost(ManagedProof.RelayDiscovery.Endpoint e) => e.Uri.IsLoopback ? e.Uri.Authority : e.Uri.IdnHost;
                while (available.Count > 0)
                {
                    var group = new List<ManagedProof.RelayDiscovery.Endpoint> { available[0] };
                    available.RemoveAt(0);
                    var names = new HashSet<string>([RelayHost(group[0])], StringComparer.OrdinalIgnoreCase);
                    int limit = selection.ExpandedRelayPool ? 4 : 2;
                    for (int i = 0; i < available.Count && group.Count < limit;)
                    {
                        if (!names.Add(RelayHost(available[i]))) { i++; continue; }
                        group.Add(available[i]); available.RemoveAt(i);
                    }
                    groups.Add(group.ToArray());
                }
                options = groups.ToArray();
            }
            else
            {
                if (room.RelayKey is null) throw new InvalidOperationException("请向房主索取新版房间码。");
                var keys = room.RelayKeys;
                var match = resolved.Where(e => keys.Contains(RelayKey(e.Uri)))
                    .DistinctBy(e => RelayKey(e.Uri)).OrderBy(e => Array.IndexOf(keys, RelayKey(e.Uri))).ToArray();
                if (match.Length == 0) throw new InvalidOperationException(host
                    ? "旧房间码的中继不在本机当前节点列表。请恢复原节点，或选择更新房间码后重开续局；游戏存档不受影响。"
                    : "当前节点列表没有匹配这个房间码的中继。请核对双方节点设置，或向房主索取新房间码。");
                options = [match];
            }
            Exception? failure = null;
            foreach (var candidates in options)
            {
                token.ThrowIfCancellationRequested();
                if (IsStoppingCurrent(lease))
                    throw new OperationCanceledException("远程联机已取消。");
                string[] keys = reuse ? room.RelayKeys : candidates.Select(r => RelayKey(r.Uri)).ToArray();
                bool useNewSingle = keys.Length == 1 && (room.BondSingle || host && !reuse);
                bool bond = keys.Length > 1 || useNewSingle;
                var links = candidates.Select(r => (Array.IndexOf(keys, RelayKey(r.Uri)) + ":" + RelayKey(r.Uri), r)).ToArray();
                bool relayConnected = false;
                var managed = new TransportSession(room, host, host ? ManagedProof.LoopbackTransport.HostIp : 0, port,
                    links, bond, selection.RedundantGamePackets, selection.LatencyFirst, message =>
                {
                    if (!host && (message.StartsWith("handshake ", StringComparison.Ordinal) ||
                        message.StartsWith("address request", StringComparison.Ordinal) ||
                        message.StartsWith("managed IPv4 assigned", StringComparison.Ordinal)))
                    {
                        Volatile.Write(ref relayConnected, true);
                        progress?.AdvanceGuest(EasyTierConnectProgress.Stage.GuestRoute);
                        LanQuickReloadProgress.NoteGuestRoute(room, localReady: true, enteringHandshake: false);
                    }
                    else if (message.StartsWith("relay link interrupted", StringComparison.Ordinal))
                        EasyTierDiagnostics.Note(lease.Diagnostic, "managed.relay.interrupted");
                    else if (message.StartsWith("relay transport reopened", StringComparison.Ordinal))
                        EasyTierDiagnostics.Note(lease.Diagnostic, "managed.relay.reopened");
                }, selection.DirectEnabled);
                lock (Gate)
                {
                    if (!ReferenceEquals(lease, _lease) || _stopping)
                    {
                        managed.Stop();
                        throw new OperationCanceledException("远程联机已取消。");
                    }
                    _process = managed;
                }
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                attempt.CancelAfter(TimeSpan.FromSeconds(host ? 5 : 24));
                try { await managed.Start(attempt.Token); }
                catch (Exception) when (token.IsCancellationRequested || IsStoppingCurrent(lease))
                {
                    managed.Stop();
                    throw new OperationCanceledException("远程联机已取消。");
                }
                catch (Exception ex) when (host && IsStartupTransportError(ex))
                {
                    failure = ex;
                    lock (Gate) if (ReferenceEquals(_process, managed)) _process = null;
                    managed.Stop();
                    try { await managed.Completion; } catch { }
                    continue;
                }
                catch (Exception ex) when (!host && IsStartupTransportError(ex))
                {
                    managed.Stop();
                    throw ClassifyStartupFailure(ex, host: false, room, Volatile.Read(ref relayConnected));
                }
                lock (Gate)
                {
                    EnsureCurrent(lease);
                    if (host)
                    {
                        room.RelayKey = keys[0]; room.BackupKey = keys.ElementAtOrDefault(1); room.BondSingle = useNewSingle;
                        room.ExtraKeys = keys.Length > 2 ? string.Join(".", keys.Skip(2)) : null;
                    }
                    var steamId = SteamInitializer.Initialized ? SteamUser.GetSteamID().m_SteamID : 0UL;
                    EasyTierHudEndpoint ep = null!;
                    ep = new EasyTierHudEndpoint(0, "", managed.Token, EasyTierHudIdentity.Clean(Environment.MachineName, 55), steamId, candidates.Length, selection.LatencyFirst, selection.RecoveryGrace)
                        { ManagedSnapshot = () => managed.Snapshot(ep) };
                    _hudEndpoint = ep;
                    if (lease.Diagnostic is { } diagnostic)
                        EasyTierDiagnostics.Attach(diagnostic, ep);
                    if (!host)
                    {
                        try
                        {
                            lease.EnetPath = new EasyTierEnetMtu(port);
                            managed.SourcePort = lease.EnetPath.Port;
                        }
                        catch (SocketException ex)
                        {
                            throw new InvalidOperationException("无法启动本地 ENet UDP 转发。请检查本机防火墙或端口占用后重试。", ex);
                        }
                    }
                }
                if (!host)
                {
                    LanQuickReloadProgress.NoteGuestRoute(room, localReady: true, enteringHandshake: true);
                    EasyTierDiagnostics.Note(lease.Diagnostic, $"easy.enet_datagram_limit configured={EasyTierEnetMtu.DatagramMtu}");
                }
                EasyTierDiagnostics.Note(lease.Diagnostic, "easy.ready");
                if (host) EasyTierDiagnostics.ObserveHostBootstrap(lease.Diagnostic);
                return lease;
            }
            if (token.IsCancellationRequested || IsStoppingCurrent(lease))
                throw new OperationCanceledException("远程联机已取消。");
            throw ClassifyStartupFailure(failure, host: true, room, relayConnected: false);
        }
        catch (Exception ex)
        {
            EasyTierDiagnostics.Note(lease.Diagnostic,
                $"easy.start.failed kind={(ex is OperationCanceledException ? "cancelled" : "startup_or_timeout")}");
            Stop(lease);
            throw;
        }
    }

    internal static void Stop()
    {
        lock (Gate) StopCore();
    }

    // Async setup from a previous session can only clean up the process it owns.
    internal static void Stop(Lease? lease)
    {
        if (lease is null) return;
        lock (Gate)
            if (ReferenceEquals(_lease, lease))
                StopCore();
    }

    internal static bool CancelGuestRecovery(INetGameService expectedService, EasyTierHudEndpoint expectedEndpoint)
    {
        Lease lease;
        lock (Gate)
        {
            if (_lease is not { Host: false } current || !expectedEndpoint.RecoveryGrace ||
                !ReferenceEquals(expectedService, _hudService) ||
                !ReferenceEquals(expectedEndpoint, GetRecoveryEndpointForService(expectedService)) ||
                !expectedService.IsConnected) return false;
            lease = current;
            _stopping = true; // fence the short window before native Quit enters our existing cleanup path
            EasyTierDiagnostics.Note(lease.Diagnostic, "game.recovery.cancelled_by_guest");
        }
        return DisconnectAndStop(lease);
    }

    internal static bool DisconnectAndStop(Lease? expected = null)
    {
        Lease? lease;
        INetGameService? service;
        lock (Gate)
        {
            lease = _lease;
            if (lease is null || (expected is not null && !ReferenceEquals(expected, lease))) return false;
            service = _hudService;
            _stopping = true;
        }

        // Give the game a chance to perform its own ENet disconnect first. Its event may stop
        // the process synchronously; Stop(lease) below remains safe in either case.
        DisconnectGame(service);
        Stop(lease);
        lock (Gate) return !ReferenceEquals(_lease, lease);
    }

    private static void DisconnectGame(INetGameService? service)
    {
        try { if (service?.IsConnected == true) service.Disconnect(NetError.Quit, now: true); }
        catch (Exception ex) { Log.Warn($"sts2_lan_connect disconnect failed: {ex.GetType().Name}"); }
    }

    // Keep a failed-to-terminate child tracked (and the stop control visible) instead of
    // discarding its PID. Never look up a process by name or touch another EasyTier instance.
    private static void StopCore()
    {
        DetachGameService();
        _hudEndpoint = null;
        _quickHold = null;
        _guestLobbyQuitDrainUntil = 0;
        var child = _process;
        var lease = _lease;
        _process = null;
        _lease = null;
        _stopping = false;
        lease?.EnetPath?.Dispose();
        if (lease is not null) lease.EnetPath = null;
        if (lease?.Diagnostic is { } diagnostic) EasyTierDiagnostics.End(diagnostic, 0);
        child?.Stop();
    }

    private static ushort ReserveUdpPort()
    {
        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return (ushort)((IPEndPoint)sock.LocalEndPoint!).Port;
    }

    internal enum RouteProbe { NotProbed, Found, Missing, CommandFailed, OutputInvalid, TimedOut }

    private static bool IsUnavailable(RouteProbe state) =>
        state is RouteProbe.CommandFailed or RouteProbe.OutputInvalid or RouteProbe.TimedOut;

    internal static bool ShouldTryNativeFromUnknownRoute(bool windows, bool host, bool rpc, bool udp,
        int unavailableInARow, long elapsedMs, bool quickReload = false) => windows && !host && rpc && udp
        && unavailableInARow >= 3 && elapsedMs >= (quickReload ? 5_000 : 8_000);

    internal static bool ShouldExtendGuestRoute(bool host, bool quickReload, bool alreadyRetried,
        bool rpc, bool udp, RouteProbe state) => !host && !quickReload && !alreadyRetried && rpc && udp
        && (state == RouteProbe.Missing || IsUnavailable(state));

    internal static RouteProbe ParseHostRoute(string output)
    {
        try
        {
            using JsonDocument parsed = EasyTierHudReader.ReadArray(output);
            foreach (JsonElement row in parsed.RootElement.EnumerateArray())
            {
                if (row.ValueKind == JsonValueKind.Object
                    && row.TryGetProperty("ipv4", out JsonElement ip)
                    && ip.ValueKind == JsonValueKind.String
                    && ip.GetString()?.Split('/')[0] == EasyTierRoom.HostIp
                    && row.TryGetProperty("path_len", out JsonElement hops)
                    && hops.ValueKind == JsonValueKind.Number && hops.TryGetInt32(out int count) && count > 0)
                    return RouteProbe.Found;
            }
            return RouteProbe.Missing;
        }
        catch (JsonException) { return RouteProbe.OutputInvalid; }
    }

    internal static bool UdpListenerExists(ushort port)
    {
        try
        {
            foreach (var ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners())
                if (ep.Port == port && (ep.Address.Equals(IPAddress.Loopback) || ep.Address.Equals(IPAddress.Any)))
                    return true;
            return false;
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            return ProbeByBind(port);
        }
    }

    private static bool ProbeByBind(ushort port)
    {
        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try { sock.Bind(new IPEndPoint(IPAddress.Loopback, port)); return false; }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse) { return true; }
    }
}
