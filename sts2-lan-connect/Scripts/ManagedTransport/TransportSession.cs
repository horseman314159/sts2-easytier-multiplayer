using System.Net;
using ManagedProof;

namespace Sts2LanConnect.Scripts;

internal sealed class TransportSession(EasyTierRoom room, bool host, uint ip, ushort port, (string Key,RelayDiscovery.Endpoint Endpoint)[] links,bool bond,bool redundant,bool latencyFirst,Action<string> linkEvent,bool directEnabled = true)
{
    private readonly object _lifeGate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _run;
    private int _allowed;
    private Peer? _solo;
    internal BondTransport? Bond { get; private set; }
    internal bool DirectEnabled => directEnabled;
    internal Peer? Peer => Bond?.Best ?? _solo;
    internal Uri Relay => links[0].Endpoint.Uri;
    internal string Token { get; } = EasyTierHudIdentity.NewToken();
    private bool _stopped;
    private bool _disposed;


    internal bool HasExited
    {
        get { lock (_lifeGate) return _run?.IsCompleted ?? _stopped; }
    }
    internal int SourcePort { set => Volatile.Write(ref _allowed, value); }
    internal Task Completion
    {
        get { lock (_lifeGate) return _run ?? Task.CompletedTask; }
    }

    internal async Task Start(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task run;
        lock (_lifeGate)
        {
            if (_stopped)
            {
                _ready.TrySetCanceled();
                throw new OperationCanceledException();
            }
            if (_run is not null)
                throw new InvalidOperationException("TransportSession already started.");
            CancellationToken lifeToken = _lifetime.Token;
            run = Task.Run(async () =>
            {
                try
                {
                    if (bond)
                    {
                        Bond = new BondTransport(host, port, room.Name, room.Secret, Token, links, () => Volatile.Read(ref _allowed), linkEvent, latencyFirst);
                        var work = Bond.Run(redundant, lifeToken);
                        if (await Task.WhenAny(Bond.Ready, work) == work) { await work; return; }
                        _ready.TrySetResult();
                        await work;
                        return;
                    }
                    await LoopbackTransport.RunAsync(room.Name, room.Secret, ip, port, Relay,
                        linkEvent, peer => { _solo = peer; _ready.TrySetResult(); }, lifeToken,
                        host ? null : () => Volatile.Read(ref _allowed), verifyRoute: true, nodeToken: Token, discovered: links[0].Endpoint.Discovered);
                }
                catch (OperationCanceledException) when (lifeToken.IsCancellationRequested) { }
                catch (Exception e) { _ready.TrySetException(e); throw; }
                finally { _ready.TrySetCanceled(); }
            });
            _run = run;
        }
        // Observe exceptional completion even after the game stops the lease.
        _ = run.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted |
          TaskContinuationOptions.ExecuteSynchronously);
        await _ready.Task.WaitAsync(token);
    }

    internal EasyTierHudSnapshot Snapshot(EasyTierHudEndpoint endpoint)
    {
        var peer=Peer;
        if (peer is null || HasExited) return new([]) { OverviewIssue=EasyTierHudIssue.RpcFailed, DetailIssue=EasyTierHudIssue.RpcFailed };
        string Ip(uint n)=>new IPAddress(new[] {(byte)(n>>24),(byte)(n>>16),(byte)(n>>8),(byte)n}).ToString();
        var physical=Bond?.Links ?? [(Relay,peer)];
        var active=physical.Where(x=>x.Peer.LinkReady && x.Peer.RelayId!=0).ToArray();
        var names=active.GroupBy(x=>x.Peer.RelayId).ToDictionary(g=>g.Key,g=>g.First().Uri.Authority);
        var seenIds = new HashSet<uint> { peer.Id };
        var rows = new List<EasyTierHudPeer>
        {
            new(peer.Id,endpoint.Hostname,endpoint.SteamId,0,endpoint.Token,Ip(peer.VirtualIp),true,false,0,0,null,
                (ulong)physical.Sum(x=>(long)x.Peer.Rx),(ulong)physical.Sum(x=>(long)x.Peer.Tx),
                (ulong)physical.Sum(x=>x.Peer.RxBytes),(ulong)physical.Sum(x=>x.Peer.TxBytes))
            { ManagedDetail=Bond is null?null:$"双发 {Bond.RedundantPackets} · 去重 {Bond.DuplicatesBeforeEnet} · 本地队列丢弃 {Bond.Drops}" }
        };
        foreach(var (uri,link) in active.DistinctBy(x=>x.Peer.RelayId))
        {
            if (!seenIds.Add(link.RelayId)) continue;
            rows.Add(new(link.RelayId,uri.IsDefaultPort?uri.Host:uri.Authority,0,0,null,null,false,true,link.RelayId,1,
                link.LastRttMs<0?null:link.LastRttMs,(ulong)link.RelayRx,(ulong)link.RelayTx,
                (ulong)link.RelayRxBytes,(ulong)link.RelayTxBytes) {Tunnel=uri.Scheme,ManagedDetail=$"重拨 {link.Reconnects} · 拒收 {link.Rejected}"});
        }
        foreach(var paths in active.OrderByDescending(x=>ReferenceEquals(x.Peer,peer))
            .SelectMany(x=>x.Peer.Routes.Select(route=>(x.Peer.RelayId,Route:route))).GroupBy(x=>x.Route.Id))
        {
            var (via,route)=paths.First();
            if (!seenIds.Add(route.Id)) continue;
            string ip=Ip(route.Ip);
            string display=EasyTierHudIdentity.Clean(route.Name??"",55);
            string? token=EasyTierHudIdentity.IsToken(display)?display:null;
            var lanes=Bond?.Observe(route.Ip)??[];
            bool directReady=Bond?.IsDirectReady(route.Ip)==true;
            string? details=lanes.Length==0?null:string.Join("；",lanes.Select(l=>
            {
                var seen = paths.FirstOrDefault(p => p.RelayId == l.Id).Route;
                string state = !l.Ready ? "未验证" : (l.Selected ? (directReady ? "备用 " : "选用 ") : "就绪 ") + (l.Rtt<0 ? "延迟未知" : $"{l.Rtt} ms");
                long now=Environment.TickCount64;
                string traffic = seen is null ? "" : $" · 通告 {Math.Max(0,now-seen.AdvertisedAt)/1000}s 前 · 收 {seen.Rx} 包/{seen.RxBytes} B · 发 {seen.Tx} 包/{seen.TxBytes} B"
                    +(seen.PacketAt>0?$" · 最近收包 {Math.Max(0,now-seen.PacketAt)/1000}s 前":"");

                return (names.TryGetValue(l.Id,out var n) ? n : l.Lane==0 ? "主线路" : "备用线路") + " " + state + traffic;
            }));
            long directRtt=directReady?Bond!.DirectRtt(route.Ip):-1;
            if(Bond?.DirectStatus(route.Ip) is {} direct) details = details is null ? direct : direct+"；"+details;
            rows.Add(new(route.Id,token is not null || display.Length==0?ip:display,0,0,token,ip,false,false,
                directReady?route.Id:Bond is null?via:Bond.NextHopFor(route.Ip),directReady?1:-1,
                directRtt>=0?directRtt:null,
                (ulong)paths.Sum(x=>x.Route.Rx),(ulong)paths.Sum(x=>x.Route.Tx),
                (ulong)paths.Sum(x=>x.Route.RxBytes),(ulong)paths.Sum(x=>x.Route.TxBytes))
                {ManagedFirstHop=!directReady,ManagedDetail=details,Nat=Bond?.NatHint(route.Ip) is {} nat?"本机 UDP：" + nat:null,Tunnel=directReady?Bond?.DirectFamily(route.Ip):null});
        }
        return new(rows);
    }

    internal void Stop()
    {
        Task? run;
        lock (_lifeGate)
        {
            if (_stopped) return;
            _stopped = true;
            run = _run;
        }
        Task cancelled = _lifetime.CancelAsync();
        Task cleanup = run is null ? cancelled : Task.WhenAll(cancelled, run);
        _ = cleanup.ContinueWith(t =>
        {
            _ = t.Exception;
            lock (_lifeGate)
            {
                if (_disposed) return;
                _disposed = true;
            }
            _lifetime.Dispose();
        }, TaskContinuationOptions.ExecuteSynchronously);
    }
}
